using System;
using Xunit;
using VardyParty.Hosting;

namespace VardyParty.Hosting.Tests;

public class ExitPeerTrackerTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private DateTimeOffset _now = Start;

    private ExitPeerTracker NewSut() => new(() => _now);

    [Fact]
    public void Count_IsZeroUntilADeviceOpensAConnection()
    {
        // Arrange
        var sut = NewSut();

        // Act
        var count = sut.Count;

        // Assert
        Assert.Equal(0, count);
    }

    [Fact]
    public void Count_CountsEachDeviceOnceHoweverManyConnectionsItHolds()
    {
        // Arrange
        var sut = NewSut();

        // Act
        sut.Opened("198.51.100.10");
        sut.Opened("198.51.100.10");
        sut.Opened("198.51.100.11");

        // Assert
        Assert.Equal(2, sut.Count);
    }

    [Fact]
    public void Count_KeepsADeviceWhileAnyConnectionIsStillOpen()
    {
        // Arrange
        var sut = NewSut();
        sut.Opened("198.51.100.10");
        sut.Opened("198.51.100.10");

        // Act
        sut.Closed("198.51.100.10");
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromMinutes(5);

        // Assert
        Assert.Equal(1, sut.Count);
    }

    [Fact]
    public void Count_KeepsADeviceForTheWindowAfterItsLastConnectionClosed()
    {
        // Arrange
        var sut = NewSut();
        sut.Opened("198.51.100.10");
        sut.Closed("198.51.100.10");

        // Act
        _now = Start + ExitPeerTracker.Window - TimeSpan.FromSeconds(1);
        var inside = sut.Count;
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        var outside = sut.Count;

        // Assert
        Assert.Equal(1, inside);
        Assert.Equal(0, outside);
    }

    [Fact]
    public void Changed_IsRaisedOnlyWhenTheCountMoves()
    {
        // Arrange
        var sut = NewSut();
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.Opened("198.51.100.10");
        sut.Opened("198.51.100.10");
        sut.Closed("198.51.100.10");
        sut.Closed("198.51.100.10");
        var afterTraffic = raised;
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        sut.Refresh();

        // Assert
        Assert.Equal(1, afterTraffic);
        Assert.Equal(2, raised);
    }

    [Fact]
    public void Clear_ForgetsEveryDeviceAndTellsListeners()
    {
        // Arrange
        var sut = NewSut();
        sut.Opened("198.51.100.10");
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.Clear();

        // Assert
        Assert.Equal(0, sut.Count);
        Assert.Equal(1, raised);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Opened_IgnoresAnUnknownCaller(string? peer)
    {
        // Arrange
        var sut = NewSut();

        // Act
        sut.Opened(peer);

        // Assert
        Assert.Equal(0, sut.Count);
    }
}
