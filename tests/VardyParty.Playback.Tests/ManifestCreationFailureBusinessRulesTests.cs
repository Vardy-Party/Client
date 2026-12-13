using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Windows AdaptiveMediaSource downloads the variant and audio playlists of a master playlist
/// itself. A host that gates them behind a session cookie answers with a 401 JSON body and AMS
/// reports ManifestParseFailure. Attaching the same URL again fails the same way.
/// </summary>
public class ManifestCreationFailureBusinessRulesTests
{
    private const string PlayingUrl = "https://edge.fictional-lane.test/live/oak/index.m3u8";
    private const string TargetUrl = "https://cdn.fictional-gate.test/room7/index.m3u8";
    private const string StartFailure = "Failed to start playback: Adaptive source failed: ManifestParseFailure";
    private const string TimeoutFailure = "Failed to start playback: Adaptive source failed: ManifestCreationTimedOut";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---------- classification ----------

    [Theory]
    [InlineData("Failed to start playback: Adaptive source failed: ManifestParseFailure", true)]
    [InlineData("adaptive source failed: manifestparsefailure", true)]
    [InlineData("Adaptive source failed: ManifestDownloadFailure", false)]
    [InlineData("Playback error", false)]
    [InlineData(null, false)]
    public void IsManifestCreationFailure_MatchesOnlyTheParseStatus(string? message, bool expected)
    {
        // Arrange

        // Act
        var result = PlaybackPolicy.IsManifestCreationFailure(message);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ClassifyPlaybackError_ManifestParseFailure_IsAnInvalidPlaylistNotTransient()
    {
        // Arrange

        // Act
        var kind = PlaybackPolicy.ClassifyPlaybackError(StartFailure);

        // Assert
        Assert.Equal(PlaybackErrorKind.TokenOrPlaylistInvalid, kind);
    }

    [Fact]
    public void ClassifyPlaybackError_ManifestCreationTimeout_IsCdnUnreachableNeverDead()
    {
        // Arrange

        // Act
        var kind = PlaybackPolicy.ClassifyPlaybackError(TimeoutFailure);

        // Assert
        Assert.Equal(PlaybackErrorKind.CdnUnreachable, kind);
    }

    [Theory]
    [InlineData(TimeoutFailure, false)]
    [InlineData(StartFailure, true)]
    public void IsMalformedPlaylistBody_OnlyAParseFailureIsAMalformedBody_NotATimeout(string message, bool expected)
    {
        // Arrange

        // Act
        var result = PlaybackPolicy.IsMalformedPlaylistBody(message);

        // Assert
        Assert.Equal(expected, result);
    }

    // ---------- session: first attach that times out ----------

    [Fact]
    public void ManifestCreationTimeout_OnAFirstAttach_KeepsTheRowUnreportedAndMovesOn()
    {
        // Arrange — nothing is playing yet (the first row after opening a game).
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(3);
        session.BeginAttach(TargetUrl);

        // Act
        var effects = session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, TimeoutFailure));

        // Assert
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.RetryFreshResolve or PlaybackEffectKind.Attach);
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.ClearResolvedUrl);
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext
                                      && e.Reason!.StartsWith(PlaybackCloseReasons.CdnUnreachable, StringComparison.Ordinal));
    }

    [Fact]
    public void ManifestCreationTimeout_OnAFirstAttachOfTheOnlyRow_ClosesUnreported()
    {
        // Arrange
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(1);
        session.BeginAttach(TargetUrl);

        // Act
        var effects = session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, TimeoutFailure));

        // Assert
        var close = Assert.Single(effects, e => e.Kind == PlaybackEffectKind.CloseSession);
        Assert.StartsWith(PlaybackCloseReasons.CdnUnreachable, close.Reason);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool or PlaybackEffectKind.RetryFreshResolve);
    }

    [Fact]
    public void ManifestCreationTimeout_OnASwitch_RevertsKeepingTheTargetUnreported()
    {
        // Arrange
        var session = PlayingThenSwitching();

        // Act
        var effects = session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, TimeoutFailure));

        // Assert
        Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.RevertToLastGood);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool or PlaybackEffectKind.RetryFreshResolve);
    }

    [Theory]
    [InlineData(TargetUrl, TargetUrl, false)]
    [InlineData(TargetUrl, "HTTPS://CDN.FICTIONAL-GATE.TEST/room7/index.m3u8", false)]
    [InlineData(TargetUrl, "https://cdn.fictional-gate.test/room7/index.m3u8?sig=2", true)]
    [InlineData(TargetUrl, "https://cdn2.fictional-gate.test/room7/index.m3u8", true)]
    [InlineData(TargetUrl, null, false)]
    [InlineData(TargetUrl, "  ", false)]
    public void ShouldAcceptFreshAfterStartFailure_OnlyAcceptsADifferentUrl(string failed, string? fresh, bool expected)
    {
        // Arrange

        // Act
        var result = PlaybackPolicy.ShouldAcceptFreshAfterStartFailure(failed, fresh);

        // Assert
        Assert.Equal(expected, result);
    }

    // ---------- session: failed switch target ----------

    [Fact]
    public void ManifestParseFailureOnSwitch_GoesStraightToOneFreshPlay_WithoutReloadingTheSameUrl()
    {
        // Arrange
        var session = PlayingThenSwitching();

        // Act
        var first = session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, StartFailure));

        // Assert
        Assert.Contains(first, e => e.Kind == PlaybackEffectKind.RetryFreshResolve);
        Assert.DoesNotContain(first, e => e.Kind == PlaybackEffectKind.Attach);
        Assert.DoesNotContain(first, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool);
        Assert.True(session.Snapshot.IsManifestCreationFailure);
    }

    [Fact]
    public void ManifestParseFailureOnSwitch_WhenFreshPlayIsUnavailable_RevertsToLastGoodAtOnce()
    {
        // Arrange
        var session = PlayingThenSwitching();
        session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, StartFailure));

        // Act
        var effects = session.NotifyFreshResolveUnavailable();

        // Assert
        var revert = Assert.Single(effects, e => e.Kind == PlaybackEffectKind.RevertToLastGood);
        Assert.Equal(PlayingUrl, revert.Url);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool);
        Assert.False(session.Snapshot.IsManifestCreationFailure);
    }

    // ---------- pool actions: the fresh URL is the one that just failed ----------

    [Fact]
    public async Task RetryFreshResolveAsync_AfterManifestParseFailure_DoesNotAttachTheSameUrlAgain()
    {
        // Arrange
        var session = PlayingThenSwitching();
        session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, StartFailure));
        var (actions, attaches, applies) = CreateActions(session, freshUrl: TargetUrl);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Empty(attaches);
        var command = Assert.Single(applies);
        Assert.True(command.AttachIsRevert);
        Assert.Equal(PlayingUrl, command.AttachUrl);
        Assert.False(command.RemoveCurrentFromPool);
        Assert.False(command.ReportFailed);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_AfterManifestParseFailure_AttachesADifferentUrl()
    {
        // Arrange
        var session = PlayingThenSwitching();
        session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, StartFailure));
        var differentUrl = "https://cdn.fictional-gate.test/room7/index.m3u8?sig=fresh";
        var (actions, attaches, applies) = CreateActions(session, freshUrl: differentUrl);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Equal(new[] { differentUrl }, attaches);
        Assert.Empty(applies);
    }

    [Fact]
    public async Task RetryFreshResolveAsync_AfterAnOrdinaryMalformedBody_StillAcceptsTheSameUrl()
    {
        // Arrange — only a manifest-creation failure changes the rule; a stable URL some CDNs re-sign stays valid.
        var session = PlayingThenSwitching();
        session.Handle(MediaEngineEvent.Error(
            session.Snapshot.AttachGeneration,
            "Source error [parsing manifest malformed] ParserException: Input does not start with the #EXTM3U header"));
        var (actions, attaches, _) = CreateActions(session, freshUrl: TargetUrl);

        // Act
        await actions.RetryFreshResolveAsync();

        // Assert
        Assert.Equal(new[] { TargetUrl }, attaches);
    }

    private static PlaybackSessionController PlayingThenSwitching()
    {
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(3);
        session.BeginAttach(PlayingUrl);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        session.BeginAttach(TargetUrl, usedCachedUrl: false, force: true);
        Assert.Equal(PlaybackSessionState.Switching, session.Snapshot.State);
        return session;
    }

    private (PlaybackPoolCommandActions Actions, List<string> Attaches, List<PlaybackCommand> Applies) CreateActions(
        PlaybackSessionController session,
        string freshUrl)
    {
        var target = _fixture.Build<EnrichedStream>()
            .With(row => row.Stream, _fixture.Build<StreamModel>()
                .With(s => s.Channel, "fictional-gate-channel")
                .With(s => s.Url, "https://fictional-gate.test/room7")
                .Create())
            .With(row => row.ResolvedM3U8Url, TargetUrl)
            .With(row => row.UnusedResolvedUrl, false)
            .With(row => row.Status, StreamResolutionStatus.Healthy)
            .Without(row => row.Health)
            .Without(row => row.RewrittenSegments)
            .Create();
        var pool = new StreamSwitchingService();
        pool.Initialize("fictional-league", "Oak Lane", "Northgate");
        pool.AddHealthyStream(target);

        var attaches = new List<string>();
        var applies = new List<PlaybackCommand>();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (_, _) => Task.FromResult<string?>(freshUrl),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: applies.Add);
        return (actions, attaches, applies);
    }
}

public class PlaybackCookieSeedsTests
{
    private static readonly Uri Manifest = new("https://playlists.fictional-lane.test/room7/index.m3u8");

    [Fact]
    public void Collect_WithRowCookieHeader_SeedsEachPairForTheManifestHost()
    {
        // Arrange
        var headers = new Dictionary<string, string> { ["cookie"] = "alpha=1; beta=two=2 ;; =skipped; gamma" };

        // Act
        var seeds = PlaybackCookieSeeds.Collect(Manifest, headers, jarCookies: null);

        // Assert
        Assert.Equal(new[] { "alpha", "beta" }, seeds.Select(s => s.Name).OrderBy(n => n));
        Assert.All(seeds, s => Assert.Equal("playlists.fictional-lane.test", s.Domain));
        Assert.All(seeds, s => Assert.Equal("/", s.Path));
        Assert.All(seeds, s => Assert.True(s.Secure));
        Assert.Equal("two=2", seeds.Single(s => s.Name == "beta").Value);
    }

    [Fact]
    public void Collect_WithJarCookies_PrefersTheJarOverTheRowHeaderByName()
    {
        // Arrange
        var headers = new Dictionary<string, string> { ["Cookie"] = "session=stale; keep=row" };
        var jar = new CookieContainer();
        jar.Add(Manifest, new Cookie("session", "fresh") { Secure = true, HttpOnly = true });
        jar.Add(Manifest, new Cookie("check", "1") { Secure = true });

        // Act
        var seeds = PlaybackCookieSeeds.Collect(Manifest, headers, jar.GetCookies(Manifest).Cast<Cookie>());

        // Assert
        Assert.Equal("fresh", seeds.Single(s => s.Name == "session").Value);
        Assert.True(seeds.Single(s => s.Name == "session").HttpOnly);
        Assert.Equal("row", seeds.Single(s => s.Name == "keep").Value);
        Assert.Equal(3, seeds.Count);
    }

    [Fact]
    public void Collect_WithLeadingDotDomainAndExpiredCookie_TrimsTheDotAndSkipsTheExpired()
    {
        // Arrange
        var live = new Cookie("live", "1", "/", ".fictional-lane.test");
        var expired = new Cookie("gone", "1", "/", ".fictional-lane.test") { Expires = DateTime.UtcNow.AddDays(-1) };

        // Act
        var seeds = PlaybackCookieSeeds.Collect(Manifest, rowHeaders: null, new[] { live, expired });

        // Assert
        var seed = Assert.Single(seeds);
        Assert.Equal("live", seed.Name);
        Assert.Equal("fictional-lane.test", seed.Domain);
    }

    [Fact]
    public void Collect_WithNoCookiesAnywhere_ReturnsNothing()
    {
        // Arrange

        // Act
        var seeds = PlaybackCookieSeeds.Collect(Manifest, new Dictionary<string, string> { ["Referer"] = "https://fictional-lane.test/" }, null);

        // Assert
        Assert.Empty(seeds);
    }
}
