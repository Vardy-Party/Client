using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VardyParty.Auth;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#493 end to end: the switch-back loop, the real probe, resolver and pool. The exit changes while
/// the abandoned stream is watched: its old link is never asked for again, and the viewer returns on a new one.
/// </summary>
public class SwitchBackAfterExitChangeEndToEndTests
{
    private const string OldLink = "https://cdn.example.test/north/old.m3u8";
    private const string NewLink = "https://cdn.example.test/north/new.m3u8";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task AfterAnExitChange_TheViewerReturnsOnANewLink_AndTheOldOneIsNeverAskedFor()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var left = Row("north", OldLink);
        var backup = Row("south", "https://cdn.example.test/south/live.m3u8");
        var pool = new StreamSwitchingService(connection: connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(left);
        pool.AddHealthyStream(backup);
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        session.Arm(SwitchBackCommands.FromRow(left, 1080)!, now);
        pool.SwitchToRow(backup);
        connection.NoteExitChanged();

        var fetched = new List<string>();
        var segment = 0;
        using var client = new HttpClient(new Scripted(request =>
        {
            fetched.Add(request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{++segment}\n#EXTINF:6,\n{segment}.ts\n"),
            };
        }));
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetM3U8UrlAsync(left.Stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _fixture.Build<M3U8Response>()
                .OmitAutoProperties()
                .With(r => r.Url, NewLink)
                .With(r => r.ResolvedUnderExit, connection.ExitGeneration)
                .Create());
        var probe = new ExitAwareSwitchBackProbe(
            new HttpSwitchBackProbe(client), pool, PlaybackUrlResolver.Bind(api.Object));
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Act
        await SwitchBackLoop.RunAsync(
            session,
            probe.ProbeAsync,
            (candidate, _, _) =>
            {
                SwitchBackCommands.RestoreAndSwitchTo(pool, candidate);
                done.Cancel();
                return Task.CompletedTask;
            },
            delay: (wait, _) =>
            {
                now += wait;
                return Task.CompletedTask;
            },
            clock: () => now,
            cancellationToken: done.Token);

        // Assert
        Assert.Equal([NewLink, NewLink], fetched);
        Assert.Same(left, pool.GetCurrentStream());
        Assert.Equal(NewLink, left.ResolvedM3U8Url);
        api.Verify(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnExitChangeDuringTheDwell_ThroughThePlayersRunner_ReturnsOnlyOnANewLink()
    {
        // Arrange: the runner has seen the old link answer twice and is waiting out the dwell.
        var connection = new LocalServiceConnection();
        var left = Row("north", OldLink);
        var backup = Row("south", "https://cdn.example.test/south/live.m3u8");
        var pool = new StreamSwitchingService(connection: connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(left);
        pool.AddHealthyStream(backup);
        var fetched = new List<string>();
        var segment = 0;
        using var client = new HttpClient(new Scripted(request =>
        {
            lock (fetched)
                fetched.Add(request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{++segment}\n#EXTINF:6,\n{segment}.ts\n"),
            };
        }));
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetM3U8UrlAsync(left.Stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _fixture.Build<M3U8Response>()
                .OmitAutoProperties()
                .With(r => r.Url, NewLink)
                .With(r => r.ResolvedUnderExit, connection.ExitGeneration)
                .Create());
        var now = _fixture.Create<DateTimeOffset>();
        var controller = new PlaybackSessionController();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The loop runs on its own thread: its clock stays still until the viewer is on the backup, as it
        // is before any switch-back on the UI thread.
        var movedToBackup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = SwitchBackRunner.Create(
            controller,
            pool,
            new ExitAwareSwitchBackProbe(new HttpSwitchBackProbe(client), pool, PlaybackUrlResolver.Bind(api.Object)),
            settledHeight: () => 720,
            runOnUi: action =>
            {
                action();
                returned.TrySetResult();
                return Task.CompletedTask;
            },
            delay: async (wait, token) =>
            {
                await movedToBackup.Task.WaitAsync(token);
                now += wait;
                if (connection.ExitGeneration == 0 && controller.SwitchBack.ConsecutiveGood >= 2)
                    connection.NoteExitChanged();
            },
            clock: () => now);

        // Act
        runner.Consider(PlaybackCommand.FromEffects([
            new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: $"{PlaybackCloseReasons.CdnUnreachable}: network connection failed")
        ]));
        pool.SwitchToRow(backup);
        runner.NoteBackupHeight(1080);
        movedToBackup.SetResult();
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(20));
        runner.Stop();

        // Assert
        Assert.Equal([OldLink, OldLink, NewLink, NewLink], fetched);
        Assert.Same(left, pool.GetCurrentStream());
        Assert.Equal(NewLink, left.ResolvedM3U8Url);
    }

    [Fact]
    public async Task ARefusalOfTheOldLinkAsTheExitChanges_DoesNotCancelTheReturn()
    {
        // Arrange: the exit changes while the old link is being fetched, and the CDN refuses it.
        var connection = new LocalServiceConnection();
        var left = Row("north", OldLink);
        var backup = Row("south", "https://cdn.example.test/south/live.m3u8");
        var pool = new StreamSwitchingService(connection: connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(left);
        pool.AddHealthyStream(backup);
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        session.Arm(SwitchBackCommands.FromRow(left, 1080)!, now);
        pool.SwitchToRow(backup);
        var segment = 0;
        using var client = new HttpClient(new Scripted(request =>
        {
            if (request.RequestUri!.AbsoluteUri == OldLink)
            {
                connection.NoteExitChanged();
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{++segment}\n#EXTINF:6,\n{segment}.ts\n"),
            };
        }));
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetM3U8UrlAsync(left.Stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _fixture.Build<M3U8Response>()
                .OmitAutoProperties()
                .With(r => r.Url, NewLink)
                .With(r => r.ResolvedUnderExit, connection.ExitGeneration)
                .Create());
        var probe = new ExitAwareSwitchBackProbe(
            new HttpSwitchBackProbe(client), pool, PlaybackUrlResolver.Bind(api.Object));
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Act
        await SwitchBackLoop.RunAsync(
            session,
            probe.ProbeAsync,
            (candidate, _, _) =>
            {
                SwitchBackCommands.RestoreAndSwitchTo(pool, candidate);
                done.Cancel();
                return Task.CompletedTask;
            },
            delay: (wait, _) =>
            {
                now += wait;
                return Task.CompletedTask;
            },
            clock: () => now,
            cancellationToken: done.Token);

        // Assert
        Assert.Same(left, pool.GetCurrentStream());
        Assert.Equal(NewLink, left.ResolvedM3U8Url);
    }

    [Fact]
    public async Task PressingNextWhileTheNewLinkIsAskedFor_CancelsTheRequest()
    {
        // Arrange: LocalService has not answered the switch-back's request for a new link.
        var connection = new LocalServiceConnection();
        var left = Row("north", OldLink);
        var backup = Row("south", "https://cdn.example.test/south/live.m3u8");
        var pool = new StreamSwitchingService(connection: connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(left);
        pool.AddHealthyStream(backup);
        using var client = new HttpClient(new Scripted(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetM3U8UrlAsync(left.Stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, string? _, string? _, string? _, CancellationToken token) =>
            {
                token.Register(() => abandoned.TrySetResult());
                asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });
        var now = _fixture.Create<DateTimeOffset>();
        var runner = SwitchBackRunner.Create(
            new PlaybackSessionController(),
            pool,
            new ExitAwareSwitchBackProbe(new HttpSwitchBackProbe(client), pool, PlaybackUrlResolver.Bind(api.Object)),
            settledHeight: () => 720,
            runOnUi: action =>
            {
                action();
                return Task.CompletedTask;
            },
            delay: (wait, _) =>
            {
                now += wait;
                return Task.CompletedTask;
            },
            clock: () => now);
        connection.NoteExitChanged();
        runner.Consider(PlaybackCommand.FromEffects([
            new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: $"{PlaybackCloseReasons.CdnUnreachable}: network connection failed")
        ]));
        pool.SwitchToRow(backup);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // Act
        runner.Consider(PlaybackCommand.FromEffects([
            new PlaybackEffect(PlaybackEffectKind.AdvanceToNext, Reason: "User next")
        ]));

        // Assert
        try
        {
            await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            // Also on a failed assert, or the loop spins on the instant delay.
            runner.Stop();
        }
    }

    [Fact]
    public void TheAppContainer_RegistersTheExitAwareSwitchBackProbe()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object); // each head registers its own
        using var provider = services.BuildServiceProvider();

        // Act
        var probe = provider.GetRequiredService<ISwitchBackProbe>();

        // Assert
        Assert.IsType<ExitAwareSwitchBackProbe>(probe);
    }

    private EnrichedStream Row(string name, string link) => _fixture.Build<EnrichedStream>()
        .OmitAutoProperties()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{name}")
            .With(s => s.Channel, $"channel {name}")
            .Create())
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .With(e => e.ResolvedM3U8Url, link)
        .With(e => e.ResolvedUnderExit, 0)
        .Create();

    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
