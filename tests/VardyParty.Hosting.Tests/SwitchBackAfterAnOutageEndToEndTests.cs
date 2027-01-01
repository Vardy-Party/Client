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
/// Real resolver, orchestrator, pool and Linux switch step: moving on by itself onto a kept link
/// keeps the return to the channel it left, the viewer's Next does not, and a channel refused as the
/// same feed leaves the retry to bring the picture back (Client#521).
/// </summary>
public class SwitchBackAfterAnOutageEndToEndTests
{
    private const string Refused = "Source error [network connection failed] ConnectException: Connection refused";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAnOutage_TheReturnStaysArmedUntilTheViewerPressesNext(bool viewerPressesNext)
    {
        // Arrange
        await using var match = await ListAsync(channels: 3);
        var (first, second, third) = (match.Rows[0], match.Rows[1], match.Rows[2]);
        var effects = match.Session.Handle(
            MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, Refused));

        // Act: the session's advance, as the Linux head applies it, then perhaps the viewer's Next.
        if (PlaybackCommand.FromEffects(effects).SwitchPoolToNext)
            await match.NextAsync();
        if (viewerPressesNext)
        {
            match.Actions.NotifyViewerNavigation(next: true);
            await match.NextAsync();
        }

        // Assert
        Assert.Equal(viewerPressesNext ? [second, third] : [second], match.Attaches);
        Assert.Equal(!viewerPressesNext, match.Session.SwitchBack.IsArmed);
        Assert.DoesNotContain(first, match.Attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALapBackToTheLeftChannel_IsNeverAttachedOverByItsOldLink(bool shownVideoAgain)
    {
        // Arrange: the first channel is left in an outage, the second plays and then fails, and the
        // pool comes back round to the first on a fresh link.
        await using var match = await ListAsync(channels: 2);
        var (first, second) = (match.Rows[0], match.Rows[1]);
        var outage = PlaybackCommand.FromEffects(
            match.Session.Handle(MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, Refused)));
        SwitchBackCommands.Apply(
            match.Session.SwitchBack, match.Session.SwitchBackEnabled, outage,
            SwitchBackCommands.FromRow(first), DateTimeOffset.UtcNow);
        match.Actions.ClearCurrentResolvedUrl();
        first.RequestHeaders = new Dictionary<string, string> { ["Cookie"] = "fb=1" };
        await match.NextAsync();
        match.Session.Handle(MediaEngineEvent.Ready(match.Session.Snapshot.AttachGeneration));
        match.Session.Handle(
            MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, "java.net.UnknownHostException"));
        match.Pool.RemoveCurrentStream();
        await match.SettledAsync();
        if (shownVideoAgain)
            match.Session.Handle(MediaEngineEvent.Ready(match.Session.Snapshot.AttachGeneration));
        var fresh = first.ResolvedM3U8Url;

        // Act: the left playlist answers twice and the host returns if it is still asked to.
        var back = match.Session.SwitchBack;
        var later = DateTimeOffset.UtcNow + PlaybackPolicy.SwitchBackMinBackupDwell;
        back.NoteProbe(playable: true, statusCode: 200, later);
        back.NoteProbe(playable: true, statusCode: 200, later);
        var decision = back.Next(later);
        if (decision.Action == SwitchBackAction.SwitchBack)
            SwitchBackCommands.RestoreAndSwitchTo(match.Pool, decision.Candidate!);
        await match.SettledAsync();

        // Assert
        Assert.Equal([second, first], match.Attaches);
        Assert.Equal(fresh, first.ResolvedM3U8Url);
        Assert.Equal(shownVideoAgain ? SwitchBackAction.Stop : SwitchBackAction.SwitchBack, decision.Action);
    }

    [Fact]
    public async Task NextOntoTheSameFeed_WithNothingElseToTry_StillBringsThePictureBackByRetrying()
    {
        // Arrange: the picture errors and its retry is asking for a link; the other channel's kept
        // link is the feed on screen.
        var link = new TaskCompletionSource();
        await using var match = await ListAsync(channels: 2, linkAnswered: link.Task);
        var (first, second) = (match.Rows[0], match.Rows[1]);
        second.ResolvedM3U8Url = first.ResolvedM3U8Url + "?token=2";
        match.Session.Handle(
            MediaEngineEvent.Error(match.Session.Snapshot.AttachGeneration, "Source error"));
        var retry = match.Actions.RetryFreshResolveAsync();
        match.Actions.NotifyViewerNavigation(next: true);
        await match.NextAsync();

        // Act
        link.SetResult();
        await retry;

        // Assert
        Assert.Equal([first], match.Attaches);
        Assert.Same(first, match.Pool.GetCurrentStream());
    }

    private sealed record Match(
        StreamSwitchingService Pool,
        List<EnrichedStream> Rows,
        PlaybackSessionController Session,
        PlaybackPoolCommandActions Actions,
        List<EnrichedStream> Attaches,
        Func<Task> NextAsync,
        Func<Task> SettledAsync,
        Func<ValueTask> Close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Close();
    }

    /// <summary>A real search lists the channels and the first one's picture is up.</summary>
    private async Task<Match> ListAsync(int channels, Task? linkAnswered = null)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2030, 1, 2, 3, 0, 0, DateTimeKind.Utc))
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
        Func<Task>? next = null;
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(new InvocationAction(call => next = (Func<Task>?)call.Arguments[3]))
            .Returns(viewer.Task);
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddMinutes(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var cancel = new CancellationTokenSource();
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        for (var step = 0; step < 500 && (pool.GetHealthyStreams().Count != channels || next is null); step++)
            await Task.Delay(20);
        Assert.Equal(channels, pool.GetHealthyStreams().Count);
        Assert.NotNull(next);

        var rows = pool.GetHealthyStreams().ToList();
        var attaches = new List<EnrichedStream>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            async (row, _) =>
            {
                await (linkAnswered ?? Task.CompletedTask);
                // As the real resolver does, the row holds the link it was just given.
                row.ResolvedM3U8Url = $"https://cdn.example.test/again/{row.Stream!.Channel}.m3u8";
                return row.ResolvedM3U8Url;
            },
            (url, cached, force) =>
            {
                attaches.Add(pool.GetCurrentStream()!);
                session.BeginAttach(url, cached, force);
            },
            _ => { });
        session.BeginAttach(rows[0].ResolvedM3U8Url!, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        pool.ConfirmPlaying(rows[0]);
        var suppressed = false;
        var linux = new LinuxIndexSwitch(actions, pool, session, _ => { }, move =>
        {
            suppressed = true;
            try { move(); }
            finally { suppressed = false; }
        }, NullLogger.Instance);
        var switched = Task.CompletedTask;
        var host = pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (!suppressed)
                switched = linux.SwitchAsync();
        }));
        // The subscription replays the current index; only later changes are switches.
        await switched;
        attaches.Clear();

        return new Match(
            pool,
            rows,
            session,
            actions,
            attaches,
            async () =>
            {
                await next!();
                await switched;
            },
            () => switched,
            async () =>
            {
                host.Dispose();
                cancel.Cancel();
                viewer.TrySetResult(PlaybackResult.Completed("User closed"));
                await Record.ExceptionAsync(() => run);
                cancel.Dispose();
            });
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
