using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.V2;
using VardyParty.Linux.Services;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Real resolver, orchestrator and pool: moving on after a failed switch never attaches the stream
/// already on screen, even when its row's address has been answered again (Client#483).
/// </summary>
public class MovingOnAfterAFailedSwitchEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AFailedSwitch_NeverAttachesTheStreamAlreadyOnScreen(int channels)
    {
        // Arrange: a real search lists the channels; the first one's picture is up.
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var candidates = Enumerable.Range(1, channels)
            .Select(number => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, Page(number)).Create())
            .ToList();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(candidates);
        var pool = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(pool);
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                Answer($"https://cdn.example.test/{new Uri(url).Host}/index.m3u8"));
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy)
            .Without(h => h.MirrorEvidence)
            .Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var listed = await UntilAsync(() => pool.GetHealthyStreams().Count == channels);
        var onScreen = pool.GetCurrentStream()!;
        var target = pool.GetHealthyStreams()[1];
        var address = onScreen.ResolvedM3U8Url!;
        var attaches = new List<EnrichedStream>();
        var session = new PlaybackSessionController();
        PlaybackPoolCommandActions actions = null!;
        var suppressed = false;
        void Suppressed(Action action)
        {
            suppressed = true;
            try { action(); }
            finally { suppressed = false; }
        }

        actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (row, _) => Task.FromResult(ReferenceEquals(row, target)
                ? null
                : $"https://cdn.example.test/again/{row.Stream!.Channel}.m3u8"),
            (_, _, _) => attaches.Add(pool.GetCurrentStream()!),
            command =>
            {
                if (command.SwitchPoolToNext)
                    pool.SwitchToNextStream();
            });
        session.BeginAttach(address, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        pool.ConfirmPlaying(onScreen);
        onScreen.ResolvedM3U8Url = "https://cdn.example.test/moved/index.m3u8";
        target.ResolvedM3U8Url = null;
        target.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };

        // Act: as a host does, attach on each index change unless it is suppressed.
        var armed = false;
        using var host = pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (armed && !suppressed)
                _ = actions.SwitchToCurrentAsync(force: false, showStatus: null, Suppressed);
        }));
        armed = true;
        pool.SwitchToStream(1);
        armed = false;
        var current = pool.GetCurrentStream();
        var third = pool.GetHealthyStreams().ElementAtOrDefault(2);
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(listed);
        Assert.DoesNotContain(onScreen, attaches);
        Assert.Equal(third is null ? [] : [third], attaches);
        Assert.Same(third ?? onScreen, current);
    }

    [Theory]
    [InlineData(2, "moved", false)]
    [InlineData(3, "moved", false)]
    [InlineData(2, null, false)]
    [InlineData(3, null, false)]
    [InlineData(2, "moved", true)]
    [InlineData(3, "moved", true)]
    [InlineData(2, null, true)]
    [InlineData(3, null, true)]
    public async Task ARowAnsweringWithTheFeedOnScreen_IsNeverAttached(
        int channels, string? newAddress, bool keptLinkOnLinux)
    {
        // Arrange: a real search lists the channels; the first one's picture is up.
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var candidates = Enumerable.Range(1, channels)
            .Select(number => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, Page(number)).Create())
            .ToList();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(candidates);
        var pool = new StreamSwitchingService();
        _fixture.Inject<IStreamSwitchingService>(pool);
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        play.SetupGet(x => x.UsesRemoteCompute).Returns(false);
        play.SetupGet(x => x.LastRemoteComputeError).Returns((string?)null);
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                Answer($"https://cdn.example.test/{new Uri(url).Host}/index.m3u8"));
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy)
            .Without(h => h.MirrorEvidence)
            .Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.Inject<IStreamResolver>(_fixture.Create<StreamResolver>());
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(viewer.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        var listed = await UntilAsync(() => pool.GetHealthyStreams().Count == channels);
        var onScreen = pool.GetCurrentStream()!;
        var target = pool.GetHealthyStreams()[1];
        var address = onScreen.ResolvedM3U8Url!;
        var attaches = new List<EnrichedStream>();
        var commands = new List<PlaybackCommand>();
        var session = new PlaybackSessionController();
        var suppressed = false;
        void Suppressed(Action action)
        {
            suppressed = true;
            try { action(); }
            finally { suppressed = false; }
        }

        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (row, _) => Task.FromResult<string?>(ReferenceEquals(row, target)
                ? address + "?session=2"
                : $"https://cdn.example.test/again/{row.Stream!.Channel}.m3u8"),
            (_, _, _) => attaches.Add(pool.GetCurrentStream()!),
            command =>
            {
                commands.Add(command);
                if (command.SwitchPoolToNext)
                    pool.SwitchToNextStream();
            });
        session.BeginAttach(address, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        pool.ConfirmPlaying(onScreen);
        onScreen.ResolvedM3U8Url = newAddress is null ? null : $"https://cdn.example.test/{newAddress}/index.m3u8";
        // A kept link is switched to by the Linux head; otherwise the row is asked for its link again.
        target.ResolvedM3U8Url = keptLinkOnLinux ? address + "?session=2" : null;
        target.UnusedResolvedUrl = keptLinkOnLinux;
        var linux = new LinuxIndexSwitch(actions, pool, session, _ => { }, Suppressed, NullLogger.Instance);
        target.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };

        // Act: as a host does, attach on each index change unless it is suppressed.
        var armed = false;
        using var host = pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (armed && !suppressed)
                _ = keptLinkOnLinux
                    ? linux.SwitchAsync()
                    : actions.SwitchToCurrentAsync(force: false, showStatus: null, Suppressed);
        }));
        armed = true;
        pool.SwitchToStream(1);
        armed = false;
        var current = pool.GetCurrentStream();
        var third = pool.GetHealthyStreams().ElementAtOrDefault(2);
        cancel.Cancel();
        viewer.TrySetResult(PlaybackResult.Completed("User closed"));
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.True(listed);
        Assert.Equal(third is null ? [] : [third], attaches);
        Assert.Same(third ?? onScreen, current);
        Assert.DoesNotContain(commands, command => command.CloseSession);
    }
    private M3U8Response Answer(string url) => _fixture.Build<M3U8Response>()
        .With(r => r.Url, url)
        .With(r => r.SelectedStream, (string?)null)
        .With(r => r.Streams, (List<string>?)null)
        .With(r => r.RequestHeaders, (Dictionary<string, string>?)null)
        .With(r => r.RewrittenSegments, (List<string>?)null)
        .Create();

    private StreamModel Page(int number) => _fixture.Build<StreamModel>()
        .With(s => s.Url, $"https://pages-{number}.example.test/match")
        .With(s => s.Channel, $"English - Channel {number}")
        .With(s => s.Source, "fb")
        .With(s => s.ResolutionStrategy, "v1")
        .With(s => s.PlayerStream, string.Empty)
        .With(s => s.PlayerStreams, [])
        .With(s => s.StreamStatus, string.Empty)
        .Create();

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        for (var step = 0; step < 500 && !condition(); step++)
            await Task.Delay(20);
        return condition();
    }

    private sealed class Indexes(Action changed) : IObserver<int>
    {
        public void OnNext(int value) => changed();

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
