using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The exit device's relay load stays bounded (TV 296, 6 Dec 2026: tracker relays failed en
/// masse, the TV ran at 200% CPU and the player stopped answering input).
/// </summary>
public sealed class VpnRelayGuardTests
{
    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void AHostThatKeepsFailing_IsBackedOff_ThenTriedAgainAfterTheBackoff()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T20:30:00Z"));
        var sut = new VpnRelayGuard(time);

        // Act
        var states = new List<bool>();
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff; i++)
        {
            states.Add(sut.IsBackedOff("www.google-analytics.com"));
            sut.RecordFailure("www.google-analytics.com");
        }

        var backedOff = sut.IsBackedOff("www.google-analytics.com");
        var otherHost = sut.IsBackedOff("hls.lshls.st");
        time.Advance(VpnRelayGuard.Backoff + TimeSpan.FromSeconds(1));
        var afterwards = sut.IsBackedOff("www.google-analytics.com");

        // Assert
        Assert.All(states, Assert.False);
        Assert.True(backedOff);
        Assert.False(otherHost);
        Assert.False(afterwards);
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void OneSuccess_ClearsAHostsFailureRun()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider());

        // Act
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff - 1; i++)
        {
            sut.RecordFailure("cdn.example");
        }

        sut.RecordSuccess("cdn.example");
        sut.RecordFailure("cdn.example");

        // Assert
        Assert.False(sut.IsBackedOff("cdn.example"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void Failures_AreLoggedAsWarningsAtMostOncePerHostPerWindow()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T20:30:00Z"));
        var sut = new VpnRelayGuard(time);

        // Act
        var first = sut.RecordFailure("s10.histats.com");
        var second = sut.RecordFailure("s10.histats.com");
        var otherHost = sut.RecordFailure("usrpubtrck.com");
        time.Advance(VpnRelayGuard.LogEvery);
        var later = sut.RecordFailure("s10.histats.com");

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.True(otherHost);
        Assert.True(later);
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public async Task Dials_AreCapped_AndTheNextOneStartsWhenASlotFrees()
    {
        // Arrange
        var sut = new VpnRelayGuard();
        var slots = new List<IDisposable>();
        for (var i = 0; i < VpnRelayGuard.MaxConcurrentDials; i++)
        {
            slots.Add(await sut.EnterDialAsync(CancellationToken.None));
        }

        // Act
        var waiting = sut.EnterDialAsync(CancellationToken.None);
        var blockedWhileFull = !waiting.IsCompleted;
        slots[0].Dispose();
        slots[0].Dispose(); // a double dispose frees one slot only
        var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.True(blockedWhileFull);
        Assert.Equal(VpnRelayGuard.MaxConcurrentDials, sut.DialsInFlight);
        next.Dispose();
        slots.Skip(1).ToList().ForEach(s => s.Dispose());
        Assert.Equal(0, sut.DialsInFlight);
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public async Task AQueuedDial_GivesUpWithItsOpenTimeout()
    {
        // Arrange
        var sut = new VpnRelayGuard();
        for (var i = 0; i < VpnRelayGuard.MaxConcurrentDials; i++)
        {
            await sut.EnterDialAsync(CancellationToken.None);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act + Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.EnterDialAsync(timeout.Token));
    }
    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void AServerOfASiteFamilyThatOpened_IsNeverBackedOff()
    {
        // Arrange — 21:08: statics2.tcpwe138stya.ru failed 3 times while logos1 on the same site opened.
        var sut = new VpnRelayGuard(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T21:08:00Z")));
        sut.RecordSuccess("logos1.tcpwe138stya.ru");

        // Act
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff * 2; i++)
        {
            sut.RecordFailure("statics2.tcpwe138stya.ru");
        }

        // Assert
        Assert.False(sut.IsBackedOff("statics2.tcpwe138stya.ru"));
        Assert.True(sut.IsKnownGood("statics2.tcpwe138stya.ru"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void AHostThatNeverOpened_IsStillBackedOff_EvenWhenOtherSitesOpened()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T21:08:00Z")));
        sut.RecordSuccess("logos1.tcpwe138stya.ru");

        // Act
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff; i++)
        {
            sut.RecordFailure("s10.histats.com");
        }

        // Assert
        Assert.True(sut.IsBackedOff("s10.histats.com"));
        Assert.False(sut.IsKnownGood("s10.histats.com"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public async Task KnownGoodSiteServers_DoNotQueueBehindTheDialCap()
    {
        // Arrange — every capped slot is held by never-reached hosts (trackers hanging on DNS).
        var sut = new VpnRelayGuard();
        sut.RecordSuccess("apis-data10.tcpwe138stya.ru");
        var held = new List<IDisposable>();
        for (var i = 0; i < VpnRelayGuard.MaxConcurrentDials; i++)
        {
            held.Add(await sut.EnterDialAsync("tracker" + i + ".example", CancellationToken.None));
        }

        // Act
        var siteDial = sut.EnterDialAsync("apis-data-defra10.tcpwe138stya.ru", CancellationToken.None);
        var junkDial = sut.EnterDialAsync("another.tracker.example", CancellationToken.None);

        // Assert
        Assert.True(siteDial.IsCompletedSuccessfully);
        Assert.False(junkDial.IsCompleted);
        Assert.Equal(VpnRelayGuard.MaxConcurrentDials, sut.DialsInFlight);
        (await siteDial).Dispose();
        held.ForEach(h => h.Dispose());
        (await junkDial.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.Equal(0, sut.DialsInFlight);
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void FailingHosts_AreRememberedOnlyUpToTheCap_OldestFirst()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayGuard(time);

        // Act
        for (var i = 0; i < VpnRelayGuard.MaxTrackedHosts * 3; i++)
        {
            sut.RecordFailure("tracker" + i + ".example");
            time.Advance(TimeSpan.FromMilliseconds(1));
        }

        // Assert
        Assert.True(sut.TrackedHosts <= VpnRelayGuard.MaxTrackedHosts);
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void HostsThatFailedLongAgoAndAreNotBackedOff_AreForgottenFirst()
    {
        // Arrange
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"));
        var sut = new VpnRelayGuard(time);
        for (var i = 0; i < VpnRelayGuard.MaxTrackedHosts - 1; i++)
        {
            sut.RecordFailure("old" + i + ".example");
        }

        time.Advance(TimeSpan.FromSeconds(20));
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff; i++)
        {
            sut.RecordFailure("busy.example");
        }

        time.Advance(TimeSpan.FromSeconds(15));

        // Act
        sut.RecordFailure("fresh.example");

        // Assert — the stale hosts went, the one still backed off stayed.
        Assert.Equal(2, sut.TrackedHosts);
        Assert.True(sut.IsBackedOff("busy.example"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void OpenedFamilies_AreRememberedOnlyUpToTheCap_OldestFirst()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider());

        // Act
        for (var i = 0; i < VpnRelayGuard.MaxKnownFamilies + 10; i++)
        {
            sut.RecordSuccess("www.site" + i + ".example");
        }

        // Assert
        Assert.Equal(VpnRelayGuard.MaxKnownFamilies, sut.KnownFamilies);
        Assert.False(sut.IsKnownGood("www.site0.example"));
        Assert.True(sut.IsKnownGood("www.site" + (VpnRelayGuard.MaxKnownFamilies + 9) + ".example"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RLY-01")]
    public void OneSiteOnASharedHostingSuffix_DoesNotVouchForItsNeighbours()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z")));
        sut.RecordSuccess("assets.alpha-fiction.pages.dev");

        // Act
        for (var i = 0; i < VpnRelayGuard.FailuresBeforeBackoff; i++)
        {
            sut.RecordFailure("beacon.beta-fiction.pages.dev");
        }

        // Assert
        Assert.True(sut.IsKnownGood("cdn.alpha-fiction.pages.dev"));
        Assert.False(sut.IsKnownGood("beacon.beta-fiction.pages.dev"));
        Assert.True(sut.IsBackedOff("beacon.beta-fiction.pages.dev"));
    }

    [Theory]
    [Trait("Protocol", "CLI-RLY-01")]
    [InlineData("assets.alpha-fiction.pages.dev", "alpha-fiction.pages.dev")]
    [InlineData("alpha-fiction.pages.dev", "alpha-fiction.pages.dev")]
    [InlineData("statics2.tcpwe138stya.ru", "tcpwe138stya.ru")]
    [InlineData("www.bbc.co.uk", "bbc.co.uk")]
    [InlineData("hls.lshls.st", "lshls.st")]
    [InlineData("candyshop.st", "candyshop.st")]
    [InlineData("192.0.2.10", "192.0.2.10")]
    public void FamilyOf_IsTheRegistrableDomain(string host, string family) =>
        Assert.Equal(family, VpnRelayGuard.FamilyOf(host));
}
