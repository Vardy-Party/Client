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
/// already on screen, even when its row's address has been answered again (Client#483); it is only
/// announced when there is a channel to move to, and starts after the one handed to the player
/// (Client#517).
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
        Deliver(pool);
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
        Deliver(pool);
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

    [Fact]
    public async Task AChannelWithAHiddenDuplicate_AndNoOtherLeft_StaysAndSaysSo()
    {
        // Arrange: three pages are listed, the third answering with the first one's feed, so the first
        // channel hides it. The first one's picture is up and the second one's switch finds nothing.
        await using var match = await ListAsync(pages: 3, channels: 2, feedOf: page => page == 3 ? 1 : page);
        var (onScreen, target) = (match.Pool.GetHealthyStreams()[0], match.Pool.GetHealthyStreams()[1]);
        match.ShowPicture(onScreen);
        target.ResolvedM3U8Url = null;
        target.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        match.Fails.Add(target);

        // Act
        await match.SwitchToAsync(1);

        // Assert
        Assert.Equal(PlaybackUrlReusePolicy.SwitchFailedText(target.Stream!.Channel), match.Statuses[^1]);
        Assert.DoesNotContain(match.Commands, command => command.SwitchPoolToNext);
        Assert.Same(onScreen, match.Pool.GetCurrentStream());
        Assert.Empty(match.Attaches);
    }

    [Fact]
    public async Task AFailedSwitch_MovesOnFromTheChannelStillLoading()
    {
        // Arrange: the first channel's picture is up, the second is attached and has shown no video, and
        // its address then moves while the switch to the third finds nothing.
        await using var match = await ListAsync(pages: 4, channels: 4, feedOf: page => page);
        var rows = match.Pool.GetHealthyStreams().ToList();
        match.ShowPicture(rows[0]);
        foreach (var row in rows)
            row.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        rows[1].ResolvedM3U8Url = null;
        await match.SwitchToAsync(1);
        rows[1].ResolvedM3U8Url = "https://cdn.example.test/moved/index.m3u8";
        rows[2].ResolvedM3U8Url = null;
        match.Fails.Add(rows[2]);

        // Act
        await match.SwitchToAsync(2);

        // Assert
        Assert.Equal([rows[1], rows[3]], match.Attaches);
        Assert.Same(rows[3], match.Pool.GetCurrentStream());
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, true)]
    public async Task AFailedSwitchAfterAnUnreachableFirstStream_DoesNotLeaveAStoppedPicture(
        bool stillNothing, bool warmedBack, bool soakHeaders, bool hadShownVideo)
    {
        // Arrange: a real search lists two channels; the first is attached and left as CDN unreachable,
        // before or after it showed video (Client#538), and the second one's switch finds nothing.
        await using var match = await ListAsync(pages: 2, channels: 2, feedOf: page => page);
        var (first, second) = (match.Pool.GetHealthyStreams()[0], match.Pool.GetHealthyStreams()[1]);
        // A link with playback headers is single-use; one without them is normally only reused.
        foreach (var row in new[] { first, second })
            row.RequestHeaders = soakHeaders ? new Dictionary<string, string> { ["Cookie"] = "fb=1" } : null;
        second.ResolvedM3U8Url = null;
        match.Fails.Add(second);
        if (hadShownVideo)
            match.ShowPicture(first);
        var left = false;
        for (var attempt = 0; attempt < 10 && !left; attempt++)
        {
            var command = PlaybackCommand.FromEffects(
                match.Session.Handle(MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, PlaybackCloseReasons.CdnUnreachable)));
            if (command.RetryFreshResolve)
                await match.Actions.RetryFreshResolveAsync();
            left = command.SwitchPoolToNext;
        }

        var address = match.Session.Snapshot.CurrentUrl;
        match.Actions.ClearCurrentResolvedUrl();
        if (warmedBack)
        {
            // Warmed again at the address it had.
            first.ResolvedM3U8Url = address;
            first.UnusedResolvedUrl = true;
        }

        if (stillNothing)
            match.Fails.Add(first);
        match.Attaches.Clear();

        // Act: the host switches to the second channel, and moving on brings it back to the first.
        await match.SwitchToAsync(1);
        await match.Settled();

        // Assert: once the first stream has shown video it counts as tried here, so it is not asked again;
        // the session closes and the search rechecks it, rather than rest on the stopped picture (Client#538).
        var closes = stillNothing || hadShownVideo;
        Assert.True(left);
        Assert.Same(first, match.Pool.GetCurrentStream());
        Assert.Equal(closes ? [] : [first], match.Attaches);
        Assert.Equal(closes, match.Commands.Any(command => command.CloseSession));
        if (closes)
            Assert.StartsWith(PlaybackCloseReasons.CdnUnreachable, match.Commands.Last(command => command.CloseSession).CloseReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelDroppedUnderTheViewer_NeverBringsBackATriedOne(bool anotherUntried)
    {
        // Arrange: a real search lists three channels; the first has been tried and the viewer is on the
        // last one.
        await using var match = await ListAsync(pages: 3, channels: 3, feedOf: page => page);
        var rows = match.Pool.GetHealthyStreams().ToList();
        await match.SwitchToAsync(2);
        match.ShowPicture(rows[2]);
        match.Pool.MarkTriedInCycle(rows[0], null, "Couldn't switch");
        if (!anotherUntried)
            match.Pool.MarkTriedInCycle(rows[1], null, "Couldn't switch");
        match.Attaches.Clear();

        // Act
        match.Pool.RemoveRow(rows[2]);
        await match.Settled();

        // Assert
        Assert.Equal(anotherUntried ? [rows[1]] : [], match.Attaches);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task ASessionThatRemovedEveryChannel_AsksAgainOnlyWhenItNeverLeftTheFirst(int channels, bool askedAgain)
    {
        // Arrange: the session opened the first channel on a cached link, and removed each channel as it
        // failed, until the pool was empty (Client#541).
        await using var match = await ListAsync(pages: channels, channels: channels, feedOf: page => page);
        const string renewed = "https://cdn.example.test/renewed/index.m3u8";
        var opened = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                url.Contains("pages-1.", StringComparison.Ordinal) ? Answer(renewed) : null);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Enqueue(url);
                return Task.FromResult(PlaybackResult.Completed("User closed"));
            });
        foreach (var row in match.Pool.GetHealthyStreams().ToList())
        {
            match.Pool.MarkTriedInCycle(row, null, "Couldn't switch");
            match.Pool.RemoveCurrentStream();
            await match.Settled();
        }

        // Act
        match.EndSession(PlaybackResult.Completed("Playback failed"));
        var asked = await UntilAsync(() => opened.Contains(renewed) || !askedAgain);
        await Task.Delay(200);

        // Assert
        Assert.True(asked);
        Assert.Equal(askedAgain ? 1 : 0, opened.Count(url => url == renewed));
    }
    [Fact]
    public async Task AFailedSessionThatMovedOn_NeverReopensTheTriedChannelItOpenedOn()
    {
        // Arrange: the session opened the first channel on a cached link, moved to the last one and marked
        // the first tried; a fresh link for the first would answer with a new address (Client#541).
        await using var match = await ListAsync(pages: 3, channels: 3, feedOf: page => page);
        var rows = match.Pool.GetHealthyStreams().ToList();
        var tried = rows[0].ResolvedM3U8Url!;
        const string renewed = "https://cdn.example.test/renewed/index.m3u8";
        match.Pool.SwitchToStream(2);
        await match.Settled();
        match.Pool.MarkTriedInCycle(rows[0], null, "Couldn't switch");
        var opened = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                url.Contains("pages-1.", StringComparison.Ordinal) ? Answer(renewed) : null);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Enqueue(url);
                return Task.FromResult(PlaybackResult.Completed("User closed"));
            });

        // Act
        match.EndSession(PlaybackResult.Completed("Playback failed"));
        var dropped = await UntilAsync(() => match.Pool.GetHealthyStreams().Count == 2);
        await Task.Delay(200);

        // Assert
        Assert.True(dropped);
        Assert.DoesNotContain(renewed, opened);
        Assert.DoesNotContain(tried, opened);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeadPlayerSessionOnTheLastChannel_NeverReopensATriedChannel(bool anotherUntried)
    {
        // Arrange: a real search lists three channels; the first has been tried and the session is on the
        // last one.
        await using var match = await ListAsync(pages: 3, channels: 3, feedOf: page => page);
        var rows = match.Pool.GetHealthyStreams().ToList();
        var tried = rows[0].ResolvedM3U8Url!;
        var untried = rows[1].ResolvedM3U8Url!;
        match.Pool.SwitchToStream(2);
        await match.Settled();
        match.Pool.MarkTriedInCycle(rows[0], null, "Couldn't switch");
        if (!anotherUntried)
            match.Pool.MarkTriedInCycle(rows[1], null, "Couldn't switch");
        var opened = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // No fresh link for the channel the session opened on, so its one retry ends there; the second
        // channel answers with its own address.
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                url.Contains("pages-2.", StringComparison.Ordinal) ? Answer(untried) : null);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Enqueue(url);
                return Task.FromResult(PlaybackResult.Completed("User closed"));
            });

        // Act
        match.EndSession(PlaybackResult.Completed("Playback failed"));
        var dropped = await UntilAsync(() => match.Pool.GetHealthyStreams().Count == 2);
        var played = await UntilAsync(() => opened.Contains(untried) || !anotherUntried);
        await Task.Delay(200);

        // Assert
        Assert.True(dropped);
        Assert.True(played);
        Assert.DoesNotContain(tried, opened);
        Assert.Equal(anotherUntried, opened.Contains(untried));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStartWithNoLink_NeverOpensATriedChannel(bool holdsALink)
    {
        // Arrange: a real search lists three channels; the first has been tried, with or without a link on it,
        // and the third will get no link when it is started.
        await using var match = await ListAsync(pages: 3, channels: 3, feedOf: page => page);
        var rows = match.Pool.GetHealthyStreams().ToList();
        var tried = $"https://cdn.example.test/kept.m3u8?e={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}";
        rows[0].ResolvedM3U8Url = holdsALink ? tried : null;
        rows[0].UnusedResolvedUrl = holdsALink;
        match.Pool.SwitchToStream(1);
        await match.Settled();
        match.Pool.MarkTriedInCycle(rows[0], null, "Couldn't switch");
        rows[2].ResolvedM3U8Url = null;
        rows[2].UnusedResolvedUrl = false;
        // The first channel gives nothing when the failed session retries it, and would answer a later ask.
        var askedOfTried = 0;
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
                url.Contains("pages-1.", StringComparison.Ordinal) && Interlocked.Increment(ref askedOfTried) > 1
                    ? Answer(tried)
                    : null);
        var opened = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Enqueue(url);
                return Task.FromResult(PlaybackResult.Completed("User closed"));
            });

        // Act: the second channel's session fails, and the chain starts the third.
        match.EndSession(PlaybackResult.Completed("Playback failed"));
        var handled = await UntilAsync(() => match.Pool.GetHealthyStreams().Count == 1);
        await Task.Delay(500);

        // Assert
        Assert.True(handled);
        Assert.DoesNotContain(tried, opened);
    }

    [Fact]
    public async Task AHeadWithItsOwnSwitch_AttachesTheAbandonedStreamAgain()
    {
        // Arrange: a real search lists two channels; the first is attached, never shows video and is left
        // as CDN unreachable.
        await using var match = await ListAsync(pages: 2, channels: 2, feedOf: page => page);
        var address = match.Session.Snapshot.CurrentUrl!;
        var left = false;
        for (var attempt = 0; attempt < 10 && !left; attempt++)
        {
            var command = PlaybackCommand.FromEffects(
                match.Session.Handle(MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, PlaybackCloseReasons.CdnUnreachable)));
            if (command.RetryFreshResolve)
                await match.Actions.RetryFreshResolveAsync();
            left = command.SwitchPoolToNext;
            if (!left)
                address = match.Session.Snapshot.CurrentUrl!;
        }

        // Act: Android asks the shared decision, then attaches without force.
        var inPlayer = match.Session.IsInPlayer(address, address);
        var effects = match.Session.BeginAttach(address);

        // Assert
        Assert.True(left);
        Assert.False(inPlayer);
        Assert.Contains(effects, effect => effect.Kind == PlaybackEffectKind.Attach);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStreamThatIsSlowToStart_IsKeptOnlyWhileStillAFirstLoad(bool outOfTime)
    {
        // Arrange: a real search lists two channels; the first is attached on a server that is slow to connect to.
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await using var match = await ListAsync(pages: 2, channels: 2, feedOf: page => page, clock: () => now);
        var wait = outOfTime
            ? PlaybackPolicy.FirstLoadLimit
            : PlaybackPolicy.StallSwitchLimit + TimeSpan.FromSeconds(4);
        var left = false;

        // Act
        for (var second = 0; second <= (int)wait.TotalSeconds; second++)
        {
            left |= match.Session.Handle(MediaEngineEvent.StallCheck(match.Session.Snapshot.AttachGeneration))
                .Any(effect => effect.Kind == PlaybackEffectKind.AdvanceToNext);
            now += TimeSpan.FromSeconds(1);
        }

        // Assert
        Assert.Equal(outOfTime, left);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AChannelLeftAsTooSlow_IsVisitedByTheViewersPress(bool next, bool linkAnswered)
    {
        // Arrange: a real search lists three channels with no playback headers; the first never starts and is
        // left for the second, which shows its picture. For Next the third has failed, so the first is ahead.
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await using var match = await ListAsync(pages: 3, channels: 3, feedOf: page => page, clock: () => now);
        var rows = match.Pool.GetHealthyStreams();
        var (first, second, third) = (rows[0], rows[1], rows[2]);
        for (var tick = 0; tick <= (int)PlaybackPolicy.FirstLoadLimit.TotalSeconds; tick++)
        {
            var command = PlaybackCommand.FromEffects(
                match.Session.Handle(MediaEngineEvent.StallCheck(match.Session.Snapshot.AttachGeneration)));
            if (command.SwitchPoolToNext)
            {
                match.Actions.ClearCurrentResolvedUrl();
                match.Pool.SwitchToNextStream();
            }

            now += TimeSpan.FromSeconds(1);
        }

        await match.Settled();
        var onSecond = ReferenceEquals(match.Pool.GetCurrentStream(), second);
        match.ShowPicture(second);
        if (next)
            match.Pool.MarkTriedInCycle(third, null, "Response code: 404");
        if (!linkAnswered)
            match.Fails.Add(first);
        match.Attaches.Clear();

        // Act
        var effects = match.Session.Handle(next ? MediaEngineEvent.UserNext() : MediaEngineEvent.UserPrevious());
        var moved = next ? match.Pool.SwitchToNextStream() : match.Pool.SwitchToPreviousStream();
        await match.Settled();

        // Assert
        Assert.True(onSecond);
        Assert.True(moved);
        Assert.Contains(effects, effect =>
            effect.Kind is PlaybackEffectKind.AdvanceToNext or PlaybackEffectKind.AdvanceToPrevious);
        if (linkAnswered)
        {
            Assert.Equal([first], match.Attaches);
        }
        else
        {
            // No link to be had: it is skipped, and nothing attaches it.
            Assert.DoesNotContain(first, match.Attaches);
            Assert.True(match.Pool.IsSkippedInCycle(first));
        }
    }

    [Fact]
    public async Task AStreamLeftForSlownessInAnOutage_IsNotReloadedOnceTheSwitchIsGivenUp()
    {
        // Arrange: a real search lists two channels; the first one's picture is up, its playlist fails to
        // reload, it is left for slowness and nothing is attached in its place.
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await using var match = await ListAsync(pages: 2, channels: 2, feedOf: page => page, clock: () => now);
        var first = match.Pool.GetHealthyStreams()[0];
        var address = match.Session.Snapshot.CurrentUrl!;
        match.Session.Handle(MediaEngineEvent.Ready(match.Session.Snapshot.AttachGeneration));
        var reload = new PlaylistReloadSession();
        reload.NoteFailure(now);
        match.Session.TrackPlaylistReload(reload);
        match.Session.Handle(MediaEngineEvent.Buffering(match.Session.Snapshot.AttachGeneration, true));
        var left = false;
        var wait = (int)(PlaybackPolicy.StallSwitchLimit + PlaybackPolicy.SlowSwitchRearmDelay).TotalSeconds + 1;
        for (var second = 0; second <= wait; second++)
        {
            left |= match.Session.Handle(MediaEngineEvent.StallCheck(match.Session.Snapshot.AttachGeneration))
                .Any(effect => effect.Kind == PlaybackEffectKind.AdvanceToNext);
            now += TimeSpan.FromSeconds(1);
        }

        // Act: a switch back onto the row holding the same link.
        first.ResolvedM3U8Url = address;
        first.UnusedResolvedUrl = true;
        match.Attaches.Clear();
        var attached = await match.Actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.True(left);
        Assert.False(attached);
        Assert.Empty(match.Attaches);
    }

    private sealed record Match(
        StreamSwitchingService Pool,
        List<EnrichedStream> Attaches,
        List<string> Statuses,
        List<PlaybackCommand> Commands,
        HashSet<EnrichedStream> Fails,
        Action<EnrichedStream> ShowPicture,
        Func<int, Task> SwitchToAsync,
        Func<ValueTask> Close,
        PlaybackSessionController Session,
        PlaybackPoolCommandActions Actions,
        Func<Task> Settled,
        Action<PlaybackResult> EndSession) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Close();
    }

    /// <summary>A real search lists the pages; a host then attaches on each index change.</summary>
    private async Task<Match> ListAsync(
        int pages, int channels, Func<int, int> feedOf, Func<DateTimeOffset>? clock = null)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2030, 1, 2, 3, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var candidates = Enumerable.Range(1, pages)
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
        var asked = 0;
        play.Setup(x => x.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) =>
            {
                Interlocked.Increment(ref asked);
                var page = Enumerable.Range(1, pages).Single(number => url == $"https://pages-{number}.example.test/match");
                return Answer($"https://cdn.example.test/feed-{feedOf(page)}/index.m3u8");
            });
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
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() =>
            {
                opened.TrySetResult();
                return viewer.Task;
            });
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        // The first pick also asks the API for links. Unset, it would get made-up headers.
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string? _, string? _, string? _, CancellationToken _) => Answer(
                $"https://cdn.example.test/feed-{feedOf(Enumerable.Range(1, pages).Single(number => url == $"https://pages-{number}.example.test/match"))}/index.m3u8"));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        Assert.True(await UntilAsync(() => pool.GetHealthyStreams().Count == channels && Volatile.Read(ref asked) >= pages));
        // A duplicate takes no number, so wait for it to be merged as well.
        Assert.True(await UntilAsync(() => pages == channels || pool.HasUntriedAfterRemovingCurrent()
            && pool.GetMergedFallbacks(pool.GetHealthyStreams()[0]).Count == pages - channels));

        // The first pick writes the row it opens: a test arranges rows only once the player has it.
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var attaches = new List<EnrichedStream>();
        var statuses = new List<string>();
        var commands = new List<PlaybackCommand>();
        var fails = new HashSet<EnrichedStream>(ReferenceEqualityComparer.Instance);
        var session = new PlaybackSessionController(clock);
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
            (row, _) => Task.FromResult(fails.Contains(row)
                ? null
                : row.ResolvedM3U8Url = $"https://cdn.example.test/again/{row.Stream!.Channel}.m3u8"),
            (url, cached, force) =>
            {
                attaches.Add(pool.GetCurrentStream()!);
                session.BeginAttach(url, cached, force);
            },
            command =>
            {
                commands.Add(command);
                if (command.SwitchPoolToNext)
                    pool.SwitchToNextStream();
            });
        var switched = Task.CompletedTask;
        async Task Settled()
        {
            Task last;
            do
            {
                last = switched;
                Deliver(pool);
                await last;
            }
            while (!ReferenceEquals(last, switched));
        }

        var host = pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (!suppressed)
                switched = actions.SwitchToCurrentAsync(force: false, statuses.Add, Suppressed);
        }));
        // The subscription replays the current index; only later changes are switches.
        await switched;
        attaches.Clear();
        statuses.Clear();

        return new Match(
            pool,
            attaches,
            statuses,
            commands,
            fails,
            row =>
            {
                session.BeginAttach(row.ResolvedM3U8Url!, usedCachedUrl: false);
                session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
                pool.ConfirmPlaying(row);
            },
            async index =>
            {
                pool.SwitchToStream(index);
                await Settled();
            },
            async () =>
            {
                host.Dispose();
                cancel.Cancel();
                viewer.TrySetResult(PlaybackResult.Completed("User closed"));
                await Record.ExceptionAsync(() => run);
                cancel.Dispose();
            },
            session,
            actions,
            Settled,
            result =>
            {
                host.Dispose();
                viewer.TrySetResult(result);
            });
    }

    /// <summary>
    /// The search can be delivering the pool's notifications on its own thread, and a switch a subscriber
    /// makes then runs there after the call that caused it has returned. Notifications keep their order,
    /// so this returns once that switch has run.
    /// </summary>
    private static void Deliver(StreamSwitchingService pool) => pool.ReturnIndexTo(pool.GetCurrentStream()!);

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
