using System;
using System.Net;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public class ExitPeerTrackerTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _peerA;
    private readonly string _peerB;

    private DateTimeOffset _now = Start;

    public ExitPeerTrackerTests()
    {
        // Documentation-range addresses (RFC 5737), so a generated peer is never this machine.
        var first = _fixture.Create<byte>();
        _peerA = $"198.51.100.{first}";
        _peerB = $"198.51.100.{(byte)(first + 1)}";
    }

    private ExitPeerTracker NewSut() => new(() => _now, _ => false);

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
        sut.Opened(_peerA);
        sut.Opened(_peerA);
        sut.Opened(_peerB);

        // Assert
        Assert.Equal(2, sut.Count);
    }

    [Fact]
    public void Count_KeepsADeviceWhileAnyConnectionIsStillOpen()
    {
        // Arrange
        var sut = NewSut();
        sut.Opened(_peerA);
        sut.Opened(_peerA);

        // Act
        sut.Closed(_peerA);
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromMinutes(5);

        // Assert
        Assert.Equal(1, sut.Count);
    }

    [Fact]
    public void Count_KeepsADeviceForTheWindowAfterItsLastConnectionClosed()
    {
        // Arrange
        var sut = NewSut();
        sut.Opened(_peerA);
        sut.Closed(_peerA);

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
        sut.Opened(_peerA);
        sut.Opened(_peerA);
        sut.Closed(_peerA);
        sut.Closed(_peerA);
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
        sut.Opened(_peerA);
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

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Opened_IgnoresLoopbackByDefault(string loopback)
    {
        // Arrange
        var sut = new ExitPeerTracker(() => _now);

        // Act
        sut.Opened(loopback);

        // Assert
        Assert.Equal(0, sut.Count);
    }

    [Fact]
    public void Opened_IgnoresThisDevicesOwnAddress_AndCountsAnotherOne()
    {
        // Arrange
        var own = IPAddress.Parse(_peerA);
        var sut = new ExitPeerTracker(() => _now, address => address.Equals(own));
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.Opened(_peerA);
        var afterOwn = sut.Count;
        sut.Opened(_peerB);

        // Assert
        Assert.Equal(0, afterOwn);
        Assert.Equal(1, sut.Count);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Closed_ForThisDevicesOwnAddress_DoesNotRaiseChanged()
    {
        // Arrange
        var own = IPAddress.Parse(_peerA);
        var sut = new ExitPeerTracker(() => _now, address => address.Equals(own));
        sut.Opened(_peerA);
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.Closed(_peerA);

        // Assert
        Assert.Equal(0, raised);
        Assert.Equal(0, sut.Count);
    }

    [Fact]
    public async Task Count_ReturnsToZero_WhenManyThreadsOpenAndCloseWhileRefreshing()
    {
        // Arrange
        var sut = NewSut();
        const int perThread = 500;
        var peers = new[] { _peerA, _peerB };

        // Act
        var workers = new Task[8];
        for (var i = 0; i < workers.Length; i++)
        {
            var peer = peers[i % peers.Length];
            workers[i] = Task.Run(() =>
            {
                for (var n = 0; n < perThread; n++)
                {
                    sut.Opened(peer);
                    sut.Refresh();
                    sut.Closed(peer);
                }
            });
        }

        await Task.WhenAll(workers);
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        sut.Refresh();

        // Assert
        Assert.Equal(0, sut.Count);
    }
}
