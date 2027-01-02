using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Playback;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Real-life business rules for <see cref="FirstPlayOpenStrategy"/> through the
/// orchestrator (all platforms). Scenarios mirror Bravia/Windows stalls:
/// two healthy → open one /play; partner warms for Next; MP harvest reuse.
/// </summary>
public class FirstPlayOpenBusinessRulesTests
{
    private const string PageUrl = "https://streams.example.com/match.html";
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _switching;
    private readonly LocalServiceConnection _connection = new();
    private readonly WarmPlaybackUrlCache _warm;
    private readonly ScriptedResolver _resolver = new();
    private readonly ResolverRaceThrottle _throttle = new();
    private readonly Game _game;

    public FirstPlayOpenBusinessRulesTests()
    {
        _fixture.GetMock<ILocalLanPlayService>()
            .Setup(x => x.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.GetMock<ILocalLanPlayService>()
            .SetupGet(x => x.UsesRemoteCompute)
            .Returns(false);
        _fixture.GetMock<IStreamHealthService>();
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        _fixture.Inject(_connection);
        _warm = new WarmPlaybackUrlCache(_connection);
        _switching = _fixture.Create<StreamSwitchingService>();
        _fixture.Inject<IStreamSwitchingService>(_switching);
        _fixture.Inject(_warm);
        _fixture.Inject(_throttle);
        _game = _fixture.Build<Game>()
            .With(g => g.Home, "Home United")
            .With(g => g.Away, "Away City")
            .With(g => g.ApiLeague, "league-alpha")
            .With(g => g.League, "League Alpha")
            .With(g => g.BBCHome, string.Empty)
            .With(g => g.BBCAway, string.Empty)
            .With(g => g.BBCLeague, string.Empty)
            .Create();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.InitializeAsync(_game, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Rule_TwoHealthyFb_OpensRecommendedWithoutWaitingOnSlowPartner()
    {
        // Arrange — 2 healthy → finding UI must not wait ~25s on dual /play race.
        var recommended = Soak("Channel North");
        var partner = Soak("Channel East");
        Candidates(recommended, partner);

        var partnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePartner = new TaskCompletionSource<M3U8Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recUrl = "https://hls.example.com/channel-north.m3u8";
        FreshPlay(recommended, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = recUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        FreshPlay(partner, async () =>
        {
            partnerStarted.TrySetResult();
            return await releasePartner.Task;
        });
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(recommended, partner));

        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(recUrl, url);
        Assert.True(partnerStarted.Task.IsCompleted, "partner warm should have started on second slot");
        Assert.False(releasePartner.Task.IsCompleted, "picture must not wait on partner /play");
        _fixture.GetMock<IApiService>().Verify(
            a => a.GetM3U8UrlAsync(
                recommended.Stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        releasePartner.TrySetResult(new M3U8Response
        {
            Url = "https://edge.example.com/channel-east.m3u8",
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        });
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_TwoHealthyFb_PartnerWarmsIntoCacheForSeamlessNext()
    {
        // Arrange
        var recommended = Soak("Channel North");
        var partner = Soak("Channel East");
        Candidates(recommended, partner);
        var partnerUrl = "https://edge2.example.com/channel-east.m3u8";
        FreshPlay(recommended, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = "https://hls.example.com/channel-north.m3u8",
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        FreshPlay(partner, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = partnerUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://streams.example.com/" },
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(recommended, partner));

        Func<Task>? onNext = null;
        var holdPlayback = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstUrl = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, next) =>
        {
            onNext = next;
            firstUrl.TrySetResult(url);
            return holdPlayback.Task;
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;

        // Act
        var start = sut.StartAsync(_game, player.Object);
        await firstUrl.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert — partner warm finishes into PutUntil while first stream plays.
        Assert.True(
            await AsyncWait.UntilAsync(() => _warm.Peek(partner) is not null),
            "partner warm never reached the warm cache");
        Assert.Equal(partnerUrl, _warm.Peek(partner)!.Response.Url);

        var now = DateTimeOffset.UtcNow;
        var warmReady = _warm.Peek(partner) is { } peek
            && peek.Expiry - now > PlaybackUrlReusePolicy.MinComfortableLife;
        Assert.True(warmReady);
        Assert.Equal(
            FirstPlayOpenStrategy.NextPrepareKind.ApplyWarmUnused,
            FirstPlayOpenStrategy.PlanNextPrepare(partner, now, warmReady));

        Assert.NotNull(onNext);
        partner.ResolvedM3U8Url = "https://cdn.example.com/burned.m3u8";
        partner.UnusedResolvedUrl = false;
        await onNext!();
        Assert.True(partner.UnusedResolvedUrl, "Next must mark warm URL unused for AttachCached");
        Assert.Equal(partnerUrl, partner.ResolvedM3U8Url);

        holdPlayback.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_V2HarvestProbeReady_OpensWithoutFreshPlay()
    {
        // Arrange — /mp streamed playlist + rewritten segments; token still has MinComfortableLife
        // vs orchestrator UtcNow (frozen fixture UzhiUrl is already past wall-clock).
        var harvestUrl =
            $"https://cdn.example.com/mp-harvest.m3u8?e={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}";
        var mp = V2Healthy("Channel MP Alpha", harvestUrl);
        Candidates(mp);
        ResolverYields(_ => _resolver.Yield(mp));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(harvestUrl, url);
        _fixture.GetMock<IApiService>().Verify(
            a => a.GetM3U8UrlAsync(
                mp.Stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_ResolvedBeforeAUseVpnFlip_FirstPlayResolvesAgain()
    {
        // Arrange - a probe-ready URL minted on the direct route; Use VPN is on by the time it plays.
        var oldUrl = $"https://cdn.example.com/old.m3u8?e={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}";
        var freshUrl = $"https://cdn.example.com/fresh.m3u8?e={DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}";
        var mp = V2Healthy("Channel MP Alpha", oldUrl);
        mp.ResolvedUnderVpn = false;
        _connection.WantsVpn = true;
        Candidates(mp);
        ResolverYields(_ => _resolver.Yield(mp));
        FreshPlay(mp, () => Task.FromResult<M3U8Response?>(new M3U8Response { Url = freshUrl, ResolvedUnderVpn = true }));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(freshUrl, url);
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_EmptyRecommended_PlaysCachedThird_WhilePartnerStillRunning()
    {
        // Arrange
        var first = Soak("Channel North");
        var partner = Soak("Channel South");
        var cached = Cached("Channel East", "https://cdn.example.com/live/east.m3u8");
        Candidates(first, partner, cached);
        var partnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePartner = new TaskCompletionSource<M3U8Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(null));
        FreshPlay(partner, async () =>
        {
            partnerStarted.TrySetResult();
            return await releasePartner.Task;
        });
        ResolverYields(_ => _resolver.Yield(first, partner, cached));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(cached.ResolvedM3U8Url, url);
        Assert.True(partnerStarted.Task.IsCompleted);
        Assert.False(releasePartner.Task.IsCompleted);
        releasePartner.TrySetResult(null);
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_AudioOnlyRecommended_FallsBackToPartnerVideo()
    {
        // Arrange
        var first = Soak("Channel North");
        var partner = Soak("Channel South");
        Candidates(first, partner);
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = "https://cdn.example.com/live/north.m3u8",
        }));
        FreshPlay(partner, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = "https://cdn.example.com/live/south.m3u8",
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(url =>
            url.Contains("north", StringComparison.Ordinal)
                ? PlaylistVideoVerdict.AudioOnly
                : PlaylistVideoVerdict.Video));
        // One scripted pass: a later ask (priority v2 ask, sweep) must not hand the
        // audio-only row out again and re-pool it after the orchestrator removed it.
        ResolverYields(_ => _resolver.YieldOnFirstAsk(first, partner));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal("https://cdn.example.com/live/south.m3u8", url);
        Assert.DoesNotContain(first, _switching.GetHealthyStreams());
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_SoloFb_OpensWithSingleFreshPlay()
    {
        // Arrange
        var only = Soak("Channel West");
        Candidates(only);
        var onlyUrl = "https://edge.example.com/channel-west.m3u8";
        FreshPlay(only, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = onlyUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Unverified));
        ResolverYields(_ => _resolver.Yield(only));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(onlyUrl, url);
        _fixture.GetMock<IApiService>().Verify(
            a => a.GetM3U8UrlAsync(
                only.Stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_PlaybackPriorityHold_BlocksFindPhaseEnter_UntilReleased()
    {
        // Arrange — find-phase EnterAsync waits while priority/race hold is up.
        using var hold = _throttle.BeginPlaybackPriority();
        Assert.True(_throttle.RaceInFlight);

        var entered = false;
        var waiting = _throttle.EnterAsync(CancellationToken.None).ContinueWith(
            t =>
            {
                entered = true;
                t.Result.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        // Act
        await Task.Delay(80);
        Assert.False(entered);
        hold.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));

        // Assert
        Assert.True(entered);
        Assert.False(_throttle.RaceInFlight);
    }

    [Fact]
    public async Task Rule_ShortLivedOpenRecommended_PlaysAppliedUrl_WithoutSecondPlay()
    {
        // Arrange
        var first = Soak("Channel North");
        var partner = Soak("Channel South");
        Candidates(first, partner);
        var expiry = DateTimeOffset.UtcNow.AddSeconds(50);
        var winnerUrl = $"https://cdn.example.com/live/north.m3u8?e={expiry.ToUnixTimeSeconds()}";
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = winnerUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        FreshPlay(partner, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = $"https://cdn.example.com/live/south.m3u8?e={expiry.ToUnixTimeSeconds()}",
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(first, partner));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(winnerUrl, url);
        _fixture.GetMock<IApiService>().Verify(
            a => a.GetM3U8UrlAsync(
                first.Stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Rule_PartnerVerdictWhilePlaying_LeavesTheViewerOnTheirChannel()
    {
        // Arrange — channel two is warming for Next while the viewer watches channel one.
        var one = Soak("Channel One");
        var two = Soak("Channel Two");
        var three = Soak("Channel Three");
        Candidates(one, two, three);
        var releasePartner = new TaskCompletionSource<M3U8Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        FreshPlay(one, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = "https://hls.example.com/channel-one.m3u8",
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        FreshPlay(two, () => releasePartner.Task);
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(one, two, three));
        var playing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            playing.TrySetResult(url);
            return close.Task;
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _resolver.DrainedAsync;
        var start = sut.StartAsync(_game, player.Object);
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attachedOn = new List<int>();
        using var indexes = _switching.CurrentStreamIndexChanged.Subscribe(attachedOn.Add);
        attachedOn.Clear();

        // Act — the partner's /play comes back empty.
        releasePartner.SetResult(null);
        var removed = await AsyncWait.UntilAsync(() => _switching.GetHealthyStreams().Count == 2);

        // Assert
        Assert.True(removed, "the partner was never removed");
        Assert.Same(one, _switching.GetCurrentStream());
        Assert.Empty(attachedOn);
        close.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // --- helpers -------------------------------------------------------------

    [Fact]
    public async Task Rule_AStartWithNoLink_NeverPlaysATriedChannelsCachedLink()
    {
        // Arrange: the first channel gets no link; the channel with a cached link has been tried this cycle.
        var first = Soak("Channel North");
        var partner = Soak("Channel South");
        var cached = Cached("Channel East", "https://cdn.example.com/live/east.m3u8");
        var partnerUrl = "https://edge.example.com/channel-south.m3u8";
        Candidates(first, partner, cached);
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(null));
        FreshPlay(partner, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = partnerUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(first, partner, cached));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = async ct =>
        {
            await _resolver.DrainedAsync(ct);
            _switching.MarkTriedInCycle(cached, null, "Couldn't switch");
        };

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(partnerUrl, url);
    }

    [Fact]
    public async Task RaceStart_WithNoLink_AndTheOnlyCachedChannelTried_PlaysNothing()
    {
        // Arrange
        var first = Soak("Channel North");
        var cached = Cached("Channel East", "https://cdn.example.com/live/east.m3u8");
        _switching.AddHealthyStream(first);
        _switching.AddHealthyStream(cached);
        _switching.MarkTriedInCycle(cached, null, "Couldn't switch");
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(null));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = _ => Task.CompletedTask;

        // Act
        var race = await sut.RaceStartAsync(_game, first, new object(), CancellationToken.None);

        // Assert
        Assert.Null(race.Play);
    }
    [Fact]
    public async Task Rule_AStartWithNoLink_NeverAsksOrOpensATriedPartner()
    {
        // Arrange: the first channel gets no link; the next one has been tried and holds none.
        var first = Soak("Channel North");
        var tried = Soak("Channel South");
        var untried = Soak("Channel East");
        var untriedUrl = "https://edge.example.com/channel-east.m3u8";
        Candidates(first, tried, untried);
        var askedTried = false;
        FreshPlay(first, () => Task.FromResult<M3U8Response?>(null));
        FreshPlay(tried, () =>
        {
            askedTried = true;
            return Task.FromResult<M3U8Response?>(new M3U8Response { Url = "https://edge.example.com/channel-south.m3u8" });
        });
        FreshPlay(untried, () => Task.FromResult<M3U8Response?>(new M3U8Response
        {
            Url = untriedUrl,
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = PageUrl },
        }));
        _fixture.Inject<IRacePlaylistProbe>(new StubProbe(_ => PlaylistVideoVerdict.Video));
        ResolverYields(_ => _resolver.Yield(first, tried, untried));
        var played = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = Player((url, _) =>
        {
            played.TrySetResult(url);
            return Task.FromResult(PlaybackResult.Completed(PlaybackCloseReasons.UserClosed));
        });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.PartnerLookoutAsync = async ct =>
        {
            await _resolver.DrainedAsync(ct);
            _switching.MarkTriedInCycle(tried, null, "Couldn't switch");
        };

        // Act
        var start = sut.StartAsync(_game, player.Object);
        var url = await played.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(untriedUrl, url);
        Assert.False(askedTried);
    }

    private EnrichedStream Soak(string name)
    {
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, $"{PageUrl}#{name}")
            .With(s => s.Channel, name)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, (string?)null)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, PageUrl)
            .With(e => e.RequestHeaders, new Dictionary<string, string> { ["Referer"] = PageUrl })
            .Without(e => e.RewrittenSegments)
            .Create();
    }

    private EnrichedStream V2Healthy(string name, string url)
    {
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, $"{PageUrl}#{name}")
            .With(s => s.Channel, name)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, url)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.UnusedResolvedUrl, false)
            .With(e => e.RewrittenSegments, new List<string> { "https://cdn.example.com/seg.exe?_s2=1" })
            .Without(e => e.RequestHeaders)
            .Create();
    }

    private EnrichedStream Cached(string name, string url)
    {
        var stream = _fixture.Build<StreamModel>()
            .With(s => s.Url, $"{PageUrl}#{name}")
            .With(s => s.Channel, name)
            .Create();
        return _fixture.Build<EnrichedStream>()
            .With(e => e.Stream, stream)
            .With(e => e.ResolvedM3U8Url, url)
            .With(e => e.Status, StreamResolutionStatus.Healthy)
            .With(e => e.Referer, PageUrl)
            .Without(e => e.RequestHeaders)
            .Without(e => e.RewrittenSegments)
            .Create();
    }

    private void Candidates(params EnrichedStream[] rows) =>
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(rows.Select(r =>
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, r.Stream).Create()).ToList());

    private void ResolverYields(Func<CancellationToken, IAsyncEnumerable<EnrichedStream>> yields) =>
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(
                It.IsAny<List<StreamModel>>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> _, int _, CancellationToken ct, Action<int>? _) => yields(ct));

    private void FreshPlay(EnrichedStream row, Func<Task<M3U8Response?>> response) =>
        _fixture.GetMock<IApiService>()
            .Setup(a => a.GetM3U8UrlAsync(
                row.Stream.Url,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(response);

    private Mock<INativeVideoPlayerService> Player(Func<string, Func<Task>?, Task<PlaybackResult>> play)
    {
        var player = _fixture.GetMock<INativeVideoPlayerService>();
        player.Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns((string url, string _, string _, Func<Task>? next, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) => play(url, next));
        return player;
    }

    private sealed class StubProbe(Func<string, PlaylistVideoVerdict> classify) : IRacePlaylistProbe
    {
        public Task<PlaylistVideoVerdict> ClassifyAsync(M3U8Response response, CancellationToken cancellationToken)
            => Task.FromResult(classify(response.Url));
    }
}
