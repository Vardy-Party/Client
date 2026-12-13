using System;
using System.Collections.Generic;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Never-reached hosts (ads, trackers) cannot hold more than a fixed number of relays open
/// at once on the exit device (TV, 12 Dec 2026: hundreds of relayed connections, two ANRs).
/// </summary>
public sealed class VpnRelayGuardActiveCapTests
{
    [Fact]
    public void RelaysBeyondTheCap_AreRefused_UntilOneCloses()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider());
        var held = new List<IDisposable>();
        for (var i = 0; i < VpnRelayGuard.MaxActiveRelays; i++)
        {
            held.Add(sut.TryEnterRelay($"tracker{i}.example")!);
        }

        // Act
        var refused = sut.TryEnterRelay("one-too-many.example");
        held[0].Dispose();
        var afterClose = sut.TryEnterRelay("one-too-many.example");

        // Assert
        Assert.Null(refused);
        Assert.NotNull(afterClose);
        Assert.Equal(VpnRelayGuard.MaxActiveRelays, sut.ActiveRelays);
    }

    [Fact]
    public void DisposingASlotTwice_ReleasesItOnce()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider());
        var slot = sut.TryEnterRelay("ads.example")!;

        // Act
        slot.Dispose();
        slot.Dispose();

        // Assert
        Assert.Equal(0, sut.ActiveRelays);
    }

    [Fact]
    public void AFamilyThatAlreadyOpened_IsNeverRefused_AndNotCounted()
    {
        // Arrange
        var sut = new VpnRelayGuard(new FakeTimeProvider());
        sut.RecordSuccess("logos1.stream-site.example");
        var held = new List<IDisposable>();
        for (var i = 0; i < VpnRelayGuard.MaxActiveRelays; i++)
        {
            held.Add(sut.TryEnterRelay($"tracker{i}.example")!);
        }

        // Act
        var pageHost = sut.TryEnterRelay("statics2.stream-site.example");

        // Assert
        Assert.NotNull(pageHost);
        Assert.Equal(VpnRelayGuard.MaxActiveRelays, sut.ActiveRelays);
    }
}
