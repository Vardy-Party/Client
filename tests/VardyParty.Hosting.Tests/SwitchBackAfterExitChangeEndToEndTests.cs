using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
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
            .ReturnsAsync(() => new M3U8Response { Url = NewLink, ResolvedUnderExit = connection.ExitGeneration });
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

    private EnrichedStream Row(string name, string link) => new()
    {
        Stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{name}")
            .With(s => s.Channel, $"channel {name}")
            .Create(),
        Status = StreamResolutionStatus.Healthy,
        ResolvedM3U8Url = link,
        ResolvedUnderExit = 0,
    };

    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
