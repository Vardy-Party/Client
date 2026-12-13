using System;
using System.Linq;
using VardyParty.Kernel;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

public class LivePageRefreshPolicyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DelayBeforeNextSweep_FewerThanTwoStreams_LeavesTheScanFloor(int working)
    {
        // Arrange
        var untilKickoff = TimeSpan.FromMinutes(20);

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(working, untilKickoff, viewerInPlayer: true);

        // Assert — scanning keeps going until a backup exists, with a floor so a pass
        // does not start again the moment the previous one finishes.
        Assert.Equal(LivePageRefreshPolicy.ScanFloor, delay);
        Assert.Equal(CdnReachabilityPolicy.FirstRecheckWithoutBackup, delay);
        Assert.NotEqual(LivePageRefreshPolicy.RestAfterBackup, delay);
        Assert.True(LivePageRefreshPolicy.KeepScanning(working));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DelayBeforeNextSweep_ScanningWithImminentKickoff_WaitsOnlyUntilKickoff(int working)
    {
        // Arrange — kickoff sooner than ScanFloor while still hunting a backup.
        var untilKickoff = TimeSpan.FromSeconds(12);

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(working, untilKickoff, viewerInPlayer: true);

        // Assert — viewer-first: ask as soon as pages may come online at kickoff.
        Assert.Equal(untilKickoff, delay);
        Assert.True(LivePageRefreshPolicy.KeepScanning(working));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DelayBeforeNextSweep_Scanning_KickoffExactlyScanFloor_DoesNotShorten(int working)
    {
        // Arrange — boundary: shorten only when untilKickoff < ScanFloor, not ==.
        var untilKickoff = LivePageRefreshPolicy.ScanFloor;

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(working, untilKickoff, viewerInPlayer: true);

        // Assert — waiting a full ScanFloor lands the ask at kickoff; do not special-case equality.
        Assert.Equal(LivePageRefreshPolicy.ScanFloor, delay);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DelayBeforeNextSweep_Scanning_PastKickoff_StillUsesScanFloor(int working)
    {
        // Arrange — untilKickoff is Zero after kickoff; must not collapse to a zero delay hammer.
        var untilKickoff = TimeSpan.Zero;

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(working, untilKickoff, viewerInPlayer: true);

        // Assert
        Assert.Equal(LivePageRefreshPolicy.ScanFloor, delay);
    }

    [Fact]
    public void DelayBeforeNextSweep_Backup_KickoffExactlyRestAfterBackup_DoesNotShortenToKickoff()
    {
        // Arrange — boundary: kickoff special-case is untilKickoff < RestAfterBackup.
        var untilKickoff = LivePageRefreshPolicy.RestAfterBackup;

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(2, untilKickoff, viewerInPlayer: true);

        // Assert
        Assert.Equal(LivePageRefreshPolicy.RestAfterBackup, delay);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void KeepScanning_IsStrictlyFewerThanTwo(int workingStreams, bool expected)
    {
        // Arrange — threshold from LivePageRefreshPolicy (fewer than two playable streams).

        // Act
        var keepScanning = LivePageRefreshPolicy.KeepScanning(workingStreams);

        // Assert
        Assert.Equal(expected, keepScanning);
    }

    [Fact]
    public void PagesToAskAgain_AllPagesOnCdnWait_ReturnsEmpty()
    {
        // Arrange — sweep must yield entirely to the CDN loop.
        var a = Page("https://fb.example/a", source: "fb", status: "ready", channel: "A");
        var b = Page("https://mp.example/b", source: "mp", status: "ready", channel: "B");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([a, b], waitingOnCdnRecheck: [a, b]);

        // Assert
        Assert.Empty(pages);
    }

    [Fact]
    public void PagesToAskAgain_DuplicateUrlsCollapsed_MpStillFirst()
    {
        // Arrange — same FB URL twice plus an MP page later in catalog order.
        var fb1 = Page("https://fb.example/same", source: "fb", status: "ready", channel: "One");
        var fb2 = Page("https://fb.example/same", source: "fb", status: "ready", channel: "Two");
        var mp = Page("https://mp.example/late", source: "mp", status: "ready", channel: "");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([fb1, fb2, mp]);

        // Assert — one FB row; MP still ahead of FB despite catalog order.
        Assert.Equal(2, pages.Count);
        Assert.Equal("https://mp.example/late", pages[0].Url);
        Assert.Equal("https://fb.example/same", pages[1].Url);
    }

    [Fact]
    public void DelayBeforeNextSweep_TwoStreams_RestsFiveMinutes()
    {
        // Arrange
        const int working = 2;

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(working, TimeSpan.Zero, viewerInPlayer: true);

        // Assert
        Assert.Equal(LivePageRefreshPolicy.RestAfterBackup, delay);
        Assert.Equal(TimeSpan.FromMinutes(5), delay);
        Assert.False(LivePageRefreshPolicy.KeepScanning(working));
    }

    [Fact]
    public void DelayBeforeNextSweep_WatchingLongBeforeKickoffWithABackup_RestsFiveMinutes()
    {
        // Arrange — a backup is already in hand and kickoff is further away than the rest.
        var untilKickoff = TimeSpan.FromMinutes(12);

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(2, untilKickoff, viewerInPlayer: true);

        // Assert
        Assert.Equal(LivePageRefreshPolicy.RestAfterBackup, delay);
        Assert.Equal(TimeSpan.FromMinutes(5), delay);
    }

    [Fact]
    public void DelayBeforeNextSweep_WatchingJustBeforeKickoffWithABackup_SweepsAtKickoff()
    {
        // Arrange — kickoff is sooner than the five-minute rest, and the viewer is already in the player.
        var untilKickoff = TimeSpan.FromMinutes(4);

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(2, untilKickoff, viewerInPlayer: true);

        // Assert
        Assert.Equal(untilKickoff, delay);
    }

    [Fact]
    public void DelayBeforeNextSweep_BackupInHandButViewerIsNotInThePlayer_RestsFiveMinutes()
    {
        // Arrange
        var untilKickoff = TimeSpan.FromMinutes(12);

        // Act
        var delay = LivePageRefreshPolicy.DelayBeforeNextSweep(2, untilKickoff, viewerInPlayer: false);

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(5), delay);
    }

    [Fact]
    public void UntilKickoff_BeforeStart_IsTheRemainingTime()
    {
        // Arrange
        var now = new DateTime(2026, 11, 27, 19, 0, 0, DateTimeKind.Utc);
        var game = new Game { Start = now.AddMinutes(8) };

        // Act
        var until = LivePageRefreshPolicy.UntilKickoff(game, now);

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(8), until);
    }

    [Fact]
    public void UntilKickoff_AfterStartOrFinishedOrUnknown_IsZero()
    {
        // Arrange
        var now = new DateTime(2026, 11, 27, 19, 0, 0, DateTimeKind.Utc);
        var started = new Game { Start = now.AddMinutes(-1) };
        var finished = new Game { Start = now.AddMinutes(10), IsFinished = true };
        var unknown = new Game();

        // Act
        var afterStart = LivePageRefreshPolicy.UntilKickoff(started, now);
        var afterFinish = LivePageRefreshPolicy.UntilKickoff(finished, now);
        var noStart = LivePageRefreshPolicy.UntilKickoff(unknown, now);

        // Assert
        Assert.Equal(TimeSpan.Zero, afterStart);
        Assert.Equal(TimeSpan.Zero, afterFinish);
        Assert.Equal(TimeSpan.Zero, noStart);
    }

    [Fact]
    public void PagesToAskAgain_OneRowPerPage_RechecksPlayableFbAndMp()
    {
        // Arrange
        var fbLive = Page("https://fb.example/live", source: "fb", status: "ready", channel: "North");
        var fbCountdown = Page("https://fb.example/soon", source: "fb", status: "countdown", channel: "Soon");
        var mpChipA = Page("https://mp.example/match", source: "mp", status: "ready", channel: "HD");
        mpChipA.PlayerStream = "HD";
        var mpChipB = Page("https://mp.example/match", source: "mp", status: "ready", channel: "SD");
        mpChipB.PlayerStream = "SD";

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([fbLive, fbCountdown, mpChipA, mpChipB]);

        // Assert — v2/MP seeds are asked before FB (viewer-first). Countdown is asked with
        // the API flag cleared. Both MP chips are one unlabeled page.
        Assert.Equal(3, pages.Count);
        Assert.Equal("https://mp.example/match", pages[0].Url);
        Assert.True(pages[0].RequiresV2StreamSelection);
        Assert.True(string.IsNullOrEmpty(pages[0].PlayerStream));
        Assert.Empty(pages[0].PlayerStreams);
        Assert.Equal("https://fb.example/live", pages[1].Url);
        Assert.False(pages[1].IsCountdown);
        Assert.Equal("https://fb.example/soon", pages[2].Url);
        Assert.False(pages[2].IsCountdown);
        Assert.Equal(1, LivePageRefreshPolicy.SlotsPerSweep);
    }

    [Fact]
    public void PagesToAskAgain_LeavesAPageTheCdnRecheckIsWaitingOn()
    {
        // Arrange
        var playable = Page("https://fb.example/live", source: "fb", status: "ready", channel: "North");
        var cdn = Page("https://fb.example/edge", source: "fb", status: "ready", channel: "South");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([playable, cdn], waitingOnCdnRecheck: [cdn]);

        // Assert — the playable page is asked again; the CDN-unreachable page stays on its back-off.
        var only = Assert.Single(pages);
        Assert.Equal("https://fb.example/live", only.Url);
    }

    [Fact]
    public void PagesToAskAgain_LeavesAConfirmedEmptyPage_AndStillAsksTheOthers()
    {
        // Arrange — LocalService loaded the first MP page cleanly and found no player and no chips.
        var empty = Page("https://mp.example/empty", source: "mp", status: "ready", channel: "");
        var other = Page("https://mp.example/other", source: "mp", status: "ready", channel: "");
        var fb = Page("https://fb.example/live", source: "fb", status: "ready", channel: "North");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([empty, other, fb], confirmedEmptyPages: [empty]);

        // Assert — the confirmed-empty page is never asked again; every other page still is.
        Assert.Equal(["https://mp.example/other", "https://fb.example/live"], pages.Select(p => p.Url));
    }

    [Fact]
    public void PagesToAskAgain_ConfirmedEmptyMatchesByNormalizedUrl_NotByRowIdentity()
    {
        // Arrange — the verdict was recorded from a chip row; the catalog holds the page under another casing.
        var catalogRow = Page("https://MP.example/Match", source: "mp", status: "ready", channel: "");
        var verdictRow = Page("https://mp.example/match", source: "mp", status: "ready", channel: "HD");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([catalogRow], confirmedEmptyPages: [verdictRow]);

        // Assert
        Assert.Empty(pages);
    }

    [Fact]
    public void PagesToAskAgain_ConfirmedEmptyAndCdnWaitingAreIndependentExclusions()
    {
        // Arrange — one page is confirmed empty, another waits on the CDN back-off, a third is a plain miss.
        var empty = Page("https://mp.example/empty", source: "mp", status: "ready", channel: "");
        var cdn = Page("https://mp.example/cdn", source: "mp", status: "ready", channel: "");
        var plainMiss = Page("https://mp.example/miss", source: "mp", status: "ready", channel: "");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain(
            [empty, cdn, plainMiss],
            waitingOnCdnRecheck: [cdn],
            confirmedEmptyPages: [empty]);

        // Assert — transient pages keep being asked; only the verdict and the CDN back-off are left out.
        var only = Assert.Single(pages);
        Assert.Equal("https://mp.example/miss", only.Url);
    }

    [Fact]
    public void PagesToAskAgain_EveryPageConfirmedEmpty_ReturnsEmpty()
    {
        // Arrange
        var a = Page("https://mp.example/a", source: "mp", status: "ready", channel: "");
        var b = Page("https://mp.example/b", source: "mp", status: "ready", channel: "");

        // Act
        var pages = LivePageRefreshPolicy.PagesToAskAgain([a, b], confirmedEmptyPages: [a, b]);

        // Assert
        Assert.Empty(pages);
    }

    [Fact]
    public void SwitchingAfterPageProbe_FailedPage_SkipsThatRow_DeferredDoesNot()
    {
        // Arrange
        var north = PoolRow("https://fb.example/north", "fb", channel: "North");
        var south = PoolRow("https://fb.example/south", "fb", channel: "South");

        // Act
        var failed = LivePageRefreshPolicy.SwitchingAfterPageProbe(
            [north, south],
            [Verdict("https://fb.example/north", StreamResolutionStatus.Failed)]);
        var deferred = LivePageRefreshPolicy.SwitchingAfterPageProbe(
            [north, south],
            [Verdict("https://fb.example/north", StreamResolutionStatus.Deferred)]);

        // Assert
        Assert.Same(north, Assert.Single(failed.Skip));
        Assert.Empty(failed.Restore);
        Assert.Empty(deferred.Skip);
        Assert.Empty(deferred.Restore);
    }

    [Fact]
    public void SwitchingAfterPageProbe_MissingChipIsSkipped_HealthyChipIsRestored_DeferredChipStays()
    {
        // Arrange
        var hd = PoolRow("https://mp.example/match", "mp", chip: "HD");
        var sd = PoolRow("https://mp.example/match", "mp", chip: "SD");
        var low = PoolRow("https://mp.example/match", "mp", chip: "Low");

        // Act — HD is healthy again, SD was not listed, Low's answer was deferred.
        var update = LivePageRefreshPolicy.SwitchingAfterPageProbe(
            [hd, sd, low],
            [
                Verdict("https://mp.example/match", StreamResolutionStatus.Healthy, "HD"),
                Verdict("https://mp.example/match", StreamResolutionStatus.Deferred, "Low")
            ]);

        // Assert
        Assert.Same(hd, Assert.Single(update.Restore));
        Assert.Same(sd, Assert.Single(update.Skip));
    }

    private static StreamModel Page(string url, string source, string status, string channel) =>
        new()
        {
            Url = url,
            Source = source,
            ResolutionStrategy = source == "mp" ? "v2" : "direct",
            StreamStatus = status,
            Channel = channel
        };

    private static EnrichedStream PoolRow(string url, string source, string? channel = null, string? chip = null) =>
        new()
        {
            Status = StreamResolutionStatus.Healthy,
            Stream = new StreamModel
            {
                Url = url,
                Source = source,
                ResolutionStrategy = source == "mp" ? "v2" : "direct",
                Channel = chip ?? channel ?? string.Empty,
                PlayerStream = chip ?? string.Empty
            }
        };

    private static EnrichedStream Verdict(string url, StreamResolutionStatus status, string? chip = null) =>
        new()
        {
            Status = status,
            Stream = new StreamModel
            {
                Url = url,
                Source = chip == null ? "fb" : "mp",
                ResolutionStrategy = chip == null ? "direct" : "v2",
                Channel = chip ?? "North",
                PlayerStream = chip ?? string.Empty
            }
        };
}
