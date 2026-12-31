using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using Xunit;
using VardyParty.TestSupport;

namespace VardyParty.Playback.Tests;

public class PlaybackPoolCommandActionsTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenResolvedUrlPresent_StillResolvesFresh()
    {
        // Arrange — find-phase URL must not be handed to ExoPlayer (one-shot soak).
        var oakLane = CreateOakLane("http://oak-lane-burned.m3u8");
        oakLane.Referer = "http://northgate.test/oak-lane";
        // Cookie-bound: the one-shot case that still re-resolves first (round 12).
        oakLane.RequestHeaders = new Dictionary<string, string> { ["Referer"] = "http://northgate.test/oak-lane", ["Cookie"] = "fb=1" };
        var (_, actions, attaches, applies, resolved, cachedFlags) = CreateSut(
            oakLane,
            freshUrl: "http://oak-lane-fresh.m3u8");

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(new[] { "http://northgate.test/oak-lane" }, resolved);
        Assert.Equal("http://oak-lane-fresh.m3u8", oakLane.ResolvedM3U8Url);
        Assert.Equal(new[] { "http://oak-lane-fresh.m3u8" }, attaches);
        Assert.Equal(new[] { false }, cachedFlags);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenFreshResolveFails_FallsBackToCachedAsUsedCached()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        oakLane.Referer = "http://northgate.test/oak-lane";
        oakLane.RequestHeaders = new Dictionary<string, string> { ["Referer"] = "http://northgate.test/oak-lane", ["Cookie"] = "fb=1" };
        var (_, actions, attaches, applies, resolved, cachedFlags) = CreateSut(
            oakLane,
            freshUrl: null);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(new[] { "http://northgate.test/oak-lane" }, resolved);
        Assert.Equal(new[] { "http://oak-lane.m3u8" }, attaches);
        Assert.Equal(new[] { true }, cachedFlags);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenResolvedUrlMissing_ResolvesThenAttaches()
    {
        // Arrange
        var oakLane = CreateOakLane(resolvedUrl: null);
        oakLane.Referer = "http://northgate.test/oak-lane";
        var (pool, actions, attaches, applies, resolved, cachedFlags) = CreateSut(
            oakLane,
            freshUrl: "http://oak-lane-fresh.m3u8");

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(new[] { "http://northgate.test/oak-lane" }, resolved);
        Assert.Equal("http://oak-lane-fresh.m3u8", oakLane.ResolvedM3U8Url);
        Assert.Equal(new[] { "http://oak-lane-fresh.m3u8" }, attaches);
        Assert.Equal(new[] { false }, cachedFlags);
        Assert.Empty(applies);
        Assert.Same(oakLane, pool.GetCurrentStream());
    }

    [Fact]
    public async Task RetryFreshResolveAsync_WhenFreshUrlDiffers_AttachesFresh()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane-cached.m3u8");
        var session = new PlaybackSessionController();
        session.BeginAttach("http://oak-lane-cached.m3u8", usedCachedUrl: true);
        var (_, actions, attaches, applies, _, _) = CreateSut(
            oakLane,
            freshUrl: "http://oak-lane-fresh.m3u8",
            session: session);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Equal(new[] { "http://oak-lane-fresh.m3u8" }, attaches);
        Assert.Empty(applies);
        Assert.Equal("http://oak-lane-fresh.m3u8", oakLane.ResolvedM3U8Url);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_WhenFreshUrlUnchanged_NotifiesUnavailable()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane-cached.m3u8");
        var session = new PlaybackSessionController();
        session.BeginAttach("http://oak-lane-cached.m3u8", usedCachedUrl: true);
        var (_, actions, attaches, applies, _, _) = CreateSut(
            oakLane,
            freshUrl: "http://oak-lane-cached.m3u8",
            session: session);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Empty(attaches);
        Assert.Single(applies);
        Assert.True(applies[0].CloseSession || applies[0].RemoveCurrentFromPool);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_AfterStartError_StillRejectsUnchangedUrl()
    {
        // Arrange — start-error fresh /play must not enter same-stream recovery
        // (which would accept an unchanged URL and raise SameStreamRetryStarted).
        var oakLane = CreateOakLane("http://oak-lane-cached.m3u8");
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(1);
        session.BeginAttach("http://oak-lane-cached.m3u8", usedCachedUrl: true);
        var gen = session.Snapshot.AttachGeneration;
        session.Handle(MediaEngineEvent.Error(gen, "403"));
        Assert.True(session.Snapshot.IsAwaitingFreshResolve);
        Assert.False(session.Snapshot.IsRecovering);
        var sameStreamSignals = 0;
        PlaybackRecoverySignals.SameStreamRetryStarted += OnSameStream;
        var (_, actions, attaches, applies, _, _) = CreateSut(
            oakLane,
            freshUrl: "http://oak-lane-cached.m3u8",
            session: session);

        try
        {
            // Act
            await actions.RetryFreshResolveAsync();

            // Assert
            Assert.Empty(attaches);
            Assert.Single(applies);
            Assert.True(applies[0].CloseSession || applies[0].RemoveCurrentFromPool);
            Assert.Equal(0, sameStreamSignals);
            Assert.False(session.Snapshot.IsRecovering);
        }
        finally
        {
            PlaybackRecoverySignals.SameStreamRetryStarted -= OnSameStream;
        }

        void OnSameStream() => sameStreamSignals++;
    }

    [Fact]
    public void ClearAndRemove_UpdatePoolAndSessionCount()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var northgate = CreateOakLane("http://northgate.m3u8");
        northgate.Stream.Channel = "northgate-channel";
        var (pool, actions, _, _, _, _) = CreateSut(oakLane, extra: northgate);

        // Act
        actions.ClearCurrentResolvedUrl();
        actions.RemoveCurrentFromPool();
        actions.SyncHealthyStreamCount();

        // Assert
        Assert.Null(oakLane.ResolvedM3U8Url);
        Assert.Single(pool.GetHealthyStreams());
        Assert.Equal("northgate-channel", pool.GetCurrentStream()?.Stream.Channel);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_WhenResolveThrows_NotifiesUnavailable()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane-cached.m3u8");
        var session = new PlaybackSessionController();
        session.BeginAttach("http://oak-lane-cached.m3u8", usedCachedUrl: true);
        var (_, actions, attaches, applies, _, _) = CreateSut(
            oakLane,
            session: session,
            resolveException: new InvalidOperationException("northgate resolve failed"));

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Empty(attaches);
        Assert.Single(applies);
        Assert.True(applies[0].CloseSession || applies[0].RemoveCurrentFromPool);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenPoolEmpty_DoesNotAttach()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var (pool, actions, attaches, applies, _, _) = CreateSut(oakLane);
        pool.RemoveCurrentStream();

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Null(pool.GetCurrentStream());
        Assert.Empty(attaches);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task AutoAdvanceOffTheLastNumber_AttachesChannelOne()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var (pool, actions, attaches, _, _, _) = CreateSut(oakLane);
        pool.AddHealthyStream(CreateOakLane("http://mill-road.m3u8", "mill-road"));
        pool.AddHealthyStream(CreateOakLane("http://ash-grove.m3u8", "ash-grove"));
        pool.SwitchToStream(2);

        // Act
        actions.RemoveCurrentFromPool();
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Same(oakLane, pool.GetCurrentStream());
        Assert.Single(attaches);
    }

    [Fact]
    public void PlaybackPoolCommandActions_LivesInPlaybackAssembly()
    {
        // Arrange
        var type = typeof(PlaybackPoolCommandActions);

        // Act
        var assemblyName = type.Assembly.GetName().Name;

        // Assert
        Assert.Equal("VardyParty.Playback", assemblyName);
    }

    [Fact]
    public void SwitchPoolToPrevious_MovesCurrentStream()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var northgate = CreateOakLane("http://northgate.m3u8");
        northgate.Stream.Channel = "northgate-channel";
        var (pool, actions, _, _, _, _) = CreateSut(oakLane, extra: northgate);
        pool.SwitchToNextStream();

        // Act
        actions.SwitchPoolToPrevious();

        // Assert
        Assert.Equal("oak-lane-channel", pool.GetCurrentStream()?.Stream.Channel);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenResolveReturnsNull_DoesNotAttach()
    {
        // Arrange
        var oakLane = CreateOakLane(resolvedUrl: null);
        var (_, actions, attaches, applies, resolved, _) = CreateSut(oakLane, freshUrl: null);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Single(resolved);
        Assert.Empty(attaches);
        Assert.Empty(applies);
        Assert.Null(oakLane.ResolvedM3U8Url);
    }

    [Fact]
    public void ClearCurrentResolvedUrl_WhenPoolEmpty_DoesNotThrow()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var (pool, actions, _, _, _, _) = CreateSut(oakLane);
        pool.RemoveCurrentStream();

        // Act
        var thrown = Record.Exception(actions.ClearCurrentResolvedUrl);

        // Assert
        Assert.Null(thrown);
        Assert.Null(pool.GetCurrentStream());
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenResolverNullAndNoUrl_DoesNotAttach()
    {
        // Arrange
        var oakLane = CreateOakLane(resolvedUrl: null);
        var (_, actions, attaches, applies, resolved, _) = CreateSut(oakLane, omitResolver: true);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Empty(resolved);
        Assert.Empty(attaches);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenResolverNull_UsesCachedUrlAsUsedCached()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane.m3u8");
        var (_, actions, attaches, applies, resolved, cachedFlags) = CreateSut(
            oakLane,
            omitResolver: true);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Empty(resolved);
        Assert.Equal(new[] { "http://oak-lane.m3u8" }, attaches);
        Assert.Equal(new[] { true }, cachedFlags);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_WhenResolverNull_NotifiesUnavailable()
    {
        // Arrange
        var oakLane = CreateOakLane("http://oak-lane-cached.m3u8");
        var session = new PlaybackSessionController();
        session.BeginAttach("http://oak-lane-cached.m3u8", usedCachedUrl: true);
        var (_, actions, attaches, applies, _, _) = CreateSut(oakLane, session: session, omitResolver: true);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Empty(attaches);
        Assert.Single(applies);
        Assert.True(applies[0].CloseSession || applies[0].RemoveCurrentFromPool);
    }

    [Fact]
    public async Task NextAfterAVpnFlip_OntoARowThatIsNotOneShot_PreparesAndStillSwitches()
    {
        // Arrange - an API-path row (no headers) resolved with the VPN on; the VPN is now off.
        var row = CreateOakLane("http://oak-lane-old-route.m3u8");
        row.RequestHeaders = null;
        row.Referer = null;
        row.ResolvedUnderVpn = true;
        var (pool, actions, attaches, _, _, _) = CreateSut(
            row, freshUrl: "http://oak-lane-fresh.m3u8", wantsVpn: false);

        // Act - what the orchestrator does to the row on Next, then what the player does.
        var plan = FirstPlayOpenStrategy.PlanNextPrepare(row, DateTimeOffset.UtcNow, warmEntryReady: false, pool.CurrentWantsVpn);
        if (plan == FirstPlayOpenStrategy.NextPrepareKind.ClearAndResolveFresh)
            row.ResolvedM3U8Url = null;
        var switched = await actions.SwitchToCurrentAsync(force: false, showStatus: null, revert => revert());

        // Assert
        Assert.True(switched);
        Assert.Equal(new[] { "http://oak-lane-fresh.m3u8" }, attaches);
    }

    [Theory]
    [InlineData(true, "http://oak-lane-fresh.m3u8")]
    [InlineData(false, null)]
    public async Task AttachCurrentFromPoolAsync_UrlFromTheOtherRoute_IsNeverAttached(bool resolveSucceeds, string? expected)
    {
        // Arrange - resolved with the VPN on; the VPN is now off.
        var row = CreateOakLane("http://oak-lane-old-route.m3u8");
        row.ResolvedUnderVpn = true;
        var (_, actions, attaches, _, _, _) = CreateSut(
            row, freshUrl: resolveSucceeds ? "http://oak-lane-fresh.m3u8" : null, wantsVpn: false);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(expected is null ? [] : new[] { expected }, attaches);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_UrlFromTheOtherRoute_AndNoResolver_IsNotAttached()
    {
        // Arrange
        var row = CreateOakLane("http://oak-lane-old-route.m3u8");
        row.ResolvedUnderVpn = true;
        var (_, actions, attaches, _, _, _) = CreateSut(row, omitResolver: true, wantsVpn: false);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Empty(attaches);
    }

    [Fact]
    public async Task AttachCurrentFromPoolAsync_WhenTheOldExitsRowCannotBeResolved_TheNextRowIsTried()
    {
        // Arrange — Client#456: the exit changed, so the first row's link is old and it gives no new one.
        var connection = new LocalServiceConnection();
        var (first, second) = (OldExitRow("oak-lane"), OldExitRow("northgate"));
        var pool = Pool(connection, first, second);
        connection.NoteExitChanged();
        var attaches = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (row, _) => Task.FromResult<string?>(ReferenceEquals(row, second) ? "https://cdn.example.test/new.m3u8" : null),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(["https://cdn.example.test/new.m3u8"], attaches);
        Assert.Same(second, pool.GetCurrentStream());
        Assert.True(pool.IsSkippedInCycle(first));
    }

    [Theory]
    [InlineData(false)] // no row gives a link
    [InlineData(true)] // the service cannot be asked
    public async Task AttachCurrentFromPoolAsync_AfterAnExitChangeWithNothingToAttach_TellsTheSession(bool serviceGone)
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var (first, second) = (OldExitRow("oak-lane"), OldExitRow("northgate"));
        var pool = Pool(connection, first, second);
        connection.NoteExitChanged();
        var attaches = new List<string>();
        var applies = new List<PlaybackCommand>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (_, _) => serviceGone
                ? Task.FromException<string?>(new InfrastructureUnavailableException("service gone"))
                : Task.FromResult<string?>(null),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: applies.Add);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert — the session ends, no row is removed, no old link is attached.
        Assert.Empty(attaches);
        Assert.True(Assert.Single(applies).CloseSession);
        Assert.Equal(2, pool.GetHealthyStreams().Count);
    }

    [Fact]
    public void SkipFailedSwitchTarget_WithNothingOnScreen_NeverAttachesALinkFromTheOldExit()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var row = OldExitRow("oak-lane");
        var pool = Pool(connection, row);
        connection.NoteExitChanged();
        var attaches = new List<string>();
        var applies = new List<PlaybackCommand>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (_, _) => Task.FromResult<string?>(null),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: applies.Add);

        // Act
        actions.SkipFailedSwitchTarget(row, playingUrl: null, showStatus: null, run => run());

        // Assert
        Assert.Empty(attaches);
        Assert.True(Assert.Single(applies).CloseSession);
    }

    [Theory]
    [InlineData(false)] // the row on the index gives no link after an exit change
    [InlineData(true)] // the row on the index already failed this cycle
    public async Task AttachCurrentFromPoolAsync_MovingOn_WithHostsFollowingTheIndex_ResolvesAndAttachesOnce(bool alreadyFailed)
    {
        // Arrange — every platform attaches from the index publication.
        var connection = new LocalServiceConnection();
        var (first, second) = (OldExitRow("oak-lane"), OldExitRow("northgate"));
        var pool = Pool(connection, first, second);
        connection.NoteExitChanged();
        if (alreadyFailed)
            pool.MarkTriedInCycle(first, null, "failed");
        var resolves = 0;
        var attaches = new List<string>();
        var answer = new TaskCompletionSource<string?>();
        var shown = new List<EnrichedStream?>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (row, _) =>
            {
                if (!ReferenceEquals(row, second))
                    return Task.FromResult<string?>(null);
                resolves++;
                return answer.Task;
            },
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });
        using var follows = pool.CurrentStreamIndexChanged.Subscribe(new Hears<int>(index =>
            _ = actions.SwitchToCurrentAsync(false, null, run => run())));
        using var overlay = pool.HealthyStreamsUpdated.Subscribe(new Hears<IReadOnlyList<EnrichedStream>>(_ =>
            shown.Add(pool.GetCurrentStream())));

        // Act
        var attaching = actions.AttachCurrentFromPoolAsync();
        answer.SetResult("https://cdn.example.test/new.m3u8");
        await attaching;

        // Assert
        Assert.Equal(1, resolves);
        Assert.Equal(["https://cdn.example.test/new.m3u8"], attaches);
        Assert.Contains(second, shown);
    }

    [Theory]
    [InlineData("none")] // the late answer is a failure
    [InlineData("link")] // the late answer is a link
    [InlineData("gone")] // the service cannot be asked
    public async Task AttachCurrentFromPoolAsync_AnAnswerAfterTheViewersNext_IsDropped(string answer)
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var rows = new[] { OldExitRow("oak-lane"), OldExitRow("northgate"), OldExitRow("westmere") };
        var pool = Pool(connection, rows);
        connection.NoteExitChanged();
        var waiting = new TaskCompletionSource<string?>();
        var attaches = new List<string>();
        var applies = new List<PlaybackCommand>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (row, _) => ReferenceEquals(row, rows[0]) ? waiting.Task : Task.FromResult<string?>(null),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: applies.Add);
        var attaching = actions.AttachCurrentFromPoolAsync();
        pool.SwitchToNextStream();

        // Act
        if (answer == "gone")
            waiting.SetException(new InfrastructureUnavailableException("service gone"));
        else
            waiting.SetResult(answer == "link" ? "https://cdn.example.test/late.m3u8" : null);
        await attaching;

        // Assert
        Assert.Empty(attaches);
        Assert.Empty(applies);
        Assert.Same(rows[1], pool.GetCurrentStream());
        Assert.False(pool.IsSkippedInCycle(rows[0]));
    }

    [Theory]
    [InlineData("passedOver")] // the row on the index already failed this cycle
    [InlineData("removed")] // the row on screen is removed and the next one attached
    [InlineData("sameRow")] // the stream on screen is attached again
    public async Task AttachCurrentFromPoolAsync_ForAnotherRow_DropsTheMeasuredPictureFirst(string how)
    {
        // Arrange — the player has measured the stream on screen; moving on publishes no index change.
        var now = DateTimeOffset.UtcNow;
        var settler = new DecodedPictureSizeSettler(() => now);
        var (first, second) = (OldExitRow("oak-lane"), OldExitRow("northgate"));
        var pool = Pool(new LocalServiceConnection(), first, second);
        pool.ConfirmPlaying(first);
        settler.Observe(1920, 1080);
        now += DecodedPictureSizeSettler.Settle;
        settler.Tick();
        if (how == "passedOver")
            pool.MarkTriedInCycle(first, null, "failed");
        if (how == "removed")
            pool.RemoveCurrentStream();
        var sizeAtAttach = new List<(int Width, int Height)?>();
        var actions = new PlaybackPoolCommandActions(
            Session(pool),
            pool,
            (_, _) => Task.FromResult<string?>("https://cdn.example.test/new.m3u8"),
            attachViaSession: (_, _, _) => sizeAtAttach.Add(settler.Published),
            applyCommand: _ => { },
            clearMeasuredPicture: settler.Reset);

        // Act
        await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.Equal(how == "sameRow" ? (1920, 1080) : null, Assert.Single(sizeAtAttach));
    }

    private sealed class Hears<T>(Action<T> next) : IObserver<T>
    {
        public void OnNext(T value) => next(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    private EnrichedStream OldExitRow(string name)
    {
        var row = CreateOakLane($"https://cdn.example.test/{name}-old.m3u8");
        row.Stream.Channel = name;
        row.Stream.Url = $"https://streams.example.test/{name}";
        row.ResolvedUnderExit = 0;
        return row;
    }

    private static StreamSwitchingService Pool(LocalServiceConnection connection, params EnrichedStream[] rows)
    {
        var pool = new StreamSwitchingService(connection: connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        foreach (var row in rows)
            pool.AddHealthyStream(row);
        return pool;
    }

    private static PlaybackSessionController Session(StreamSwitchingService pool)
    {
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(pool.GetHealthyStreams().Count);
        return session;
    }

    private EnrichedStream CreateOakLane(string? resolvedUrl, string lane = "oak-lane")
        => _fixture.Build<EnrichedStream>()
            .With(stream => stream.Stream, _fixture.Build<Stream>()
                .With(s => s.Channel, $"{lane}-channel")
                .With(s => s.Url, $"http://northgate.test/{lane}")
                .Create())
            .With(stream => stream.ResolvedM3U8Url, resolvedUrl)
            .With(stream => stream.UnusedResolvedUrl, false)
            .With(stream => stream.Status, StreamResolutionStatus.Healthy)
            .With(stream => stream.Referer, "http://northgate.test/oak-lane")
            .With(stream => stream.RequestHeaders, new Dictionary<string, string>
            {
                ["Referer"] = "http://northgate.test/oak-lane",
            })
            .Without(stream => stream.Health)
            .Without(stream => stream.RewrittenSegments)
            .Create();

    private (
        StreamSwitchingService Pool,
        PlaybackPoolCommandActions Actions,
        List<string> Attaches,
        List<PlaybackCommand> Applies,
        List<string> ResolvedReferers,
        List<bool> UsedCachedFlags)
        CreateSut(
            EnrichedStream current,
            EnrichedStream? extra = null,
            string? freshUrl = null,
            PlaybackSessionController? session = null,
            Exception? resolveException = null,
            bool omitResolver = false,
            bool? wantsVpn = null)
    {
        var pool = wantsVpn is { } wants
            ? new StreamSwitchingService(connection: new LocalServiceConnection { WantsVpn = wants })
            : new StreamSwitchingService();
        pool.Initialize("northgate-league", "Oak Lane", "Northgate");
        pool.AddHealthyStream(current);
        if (extra != null)
            pool.AddHealthyStream(extra);

        session ??= new PlaybackSessionController();
        session.SetHealthyStreamCount(pool.GetHealthyStreams().Count);

        var attaches = new List<string>();
        var applies = new List<PlaybackCommand>();
        var resolved = new List<string>();
        var cachedFlags = new List<bool>();

        ResolveFreshPlaybackUrlAsync? resolve = omitResolver
            ? null
            : (stream, _) =>
            {
                resolved.Add(stream.Referer ?? string.Empty);
                if (resolveException != null)
                    return Task.FromException<string?>(resolveException);
                return Task.FromResult(freshUrl);
            };

        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            resolve,
            attachViaSession: (url, usedCached, _) =>
            {
                attaches.Add(url);
                cachedFlags.Add(usedCached);
            },
            applyCommand: applies.Add);

        return (pool, actions, attaches, applies, resolved, cachedFlags);
    }
}
