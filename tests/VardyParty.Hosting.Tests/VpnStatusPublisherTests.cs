using System;
using VardyParty.Ports;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Tasks;
using System.Threading;
using System.Linq;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnStatusPublisherTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TryMove_WhenKeyMatchesInitialKey_DoesNotMoveOrCount()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);

        // Act
        var moved = sut.TryMove(key);

        // Assert
        Assert.False(moved);
        Assert.Equal(0, sut.ChangeCount);
    }

    [Fact]
    public void TryMove_WhenKeyDiffers_MovesAndCountsOnce()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);

        // Act
        var moved = sut.TryMove(key + 1);
        var repeated = sut.TryMove(key + 1);

        // Assert
        Assert.True(moved);
        Assert.False(repeated);
        Assert.Equal(1, sut.ChangeCount);
    }

    [Fact]
    public void TryMove_WhenForcedWithSameKey_MovesAndCounts()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);

        // Act
        var moved = sut.TryMove(key, force: true);

        // Assert
        Assert.True(moved);
        Assert.Equal(1, sut.ChangeCount);
    }

    [Fact]
    public void TryMove_DoesNotRaiseChangedItself()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.TryMove(key + 1);

        // Assert
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Record_WithSameKey_StillCountsAndStoresKey()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);

        // Act
        sut.Record(key);
        sut.Record(key);
        var movedAfterRecord = sut.TryMove(key);

        // Assert
        Assert.Equal(2, sut.ChangeCount);
        Assert.False(movedAfterRecord);
    }

    [Fact]
    public void Record_ThenDifferentKey_IsNoLongerSuppressed()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);
        sut.Record(key + 5);

        // Act
        var moved = sut.TryMove(key);

        // Assert
        Assert.True(moved);
    }

    [Fact]
    public void Announce_CountsAndRaisesChangedForEverySubscriber()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        var first = 0;
        var second = 0;
        sut.Changed += () => first++;
        sut.Changed += () => second++;

        // Act
        sut.Announce();

        // Assert
        Assert.Equal(1, first);
        Assert.Equal(1, second);
        Assert.Equal(1, sut.ChangeCount);
    }

    [Fact]
    public void Raise_RaisesChangedWithoutCounting()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        var raised = 0;
        sut.Changed += () => raised++;

        // Act
        sut.Raise();

        // Assert
        Assert.Equal(1, raised);
        Assert.Equal(0, sut.ChangeCount);
    }

    [Fact]
    public void Raise_AfterUnsubscribe_DoesNotCallHandler()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        var raised = 0;
        Action handler = () => raised++;
        sut.Changed += handler;
        sut.Changed -= handler;

        // Act
        sut.Raise();

        // Assert
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Raise_WithNoSubscribers_DoesNotThrow()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());

        // Act
        var ex = Record.Exception(sut.Raise);

        // Assert
        Assert.Null(ex);
    }

    [Fact]
    public async Task Announce_FromManyThreads_CountsEveryChange()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        var raised = 0;
        sut.Changed += () => Interlocked.Increment(ref raised);

        // Act
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 250; i++)
            {
                sut.Announce();
            }
        })));

        // Assert
        Assert.Equal(2000, sut.ChangeCount);
        Assert.Equal(2000, raised);
    }

    [Fact]
    public async Task TryMove_FromManyThreadsWithTheSameNewKey_MovesExactlyOnce()
    {
        // Arrange
        var key = _fixture.Create<int>();
        var sut = new VpnStatusPublisher(key);
        var moved = 0;

        // Act
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            if (sut.TryMove(key + 1))
            {
                Interlocked.Increment(ref moved);
            }
        })));

        // Assert
        Assert.Equal(1, moved);
        Assert.Equal(1, sut.ChangeCount);
    }

    [Fact]
    public void Announce_AfterASubscriberJoinsLate_OnlyTheLaterChangesReachIt()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        sut.Announce();
        var seen = 0;
        sut.Changed += () => seen++;

        // Act
        sut.Announce();
        sut.Announce();

        // Assert
        Assert.Equal(2, seen);
        Assert.Equal(3, sut.ChangeCount);
    }

    [Fact]
    public void Raise_WhenASubscriberThrows_TheExceptionReachesTheCaller()
    {
        // Arrange
        var sut = new VpnStatusPublisher(_fixture.Create<int>());
        sut.Changed += () => throw new InvalidOperationException(_fixture.Create<string>());

        // Act
        var ex = Record.Exception(sut.Raise);

        // Assert
        Assert.IsType<InvalidOperationException>(ex);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 1, true)]
    [InlineData(5, 5, false)]
    [InlineData(-3, 3, true)]
    public void TryMove_ComparesOnlyWithTheLastStoredKey(int initial, int next, bool expected)
    {
        // Arrange
        var sut = new VpnStatusPublisher(initial);

        // Act
        var moved = sut.TryMove(next);

        // Assert
        Assert.Equal(expected, moved);
    }

    [Fact]
    public async Task TheFacade_ReportsOnePublishPerStateMove_NotOnePerCall()
    {
        // Arrange
        var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(false, canPromptForProfile: false),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        using var _ = coordinator;
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnSnapshot(false, false, false, null, null, null, null, null));
        var raised = 0;
        coordinator.Changed += () => raised++;

        // Act
        await coordinator.RefreshAsync();
        var afterFirst = raised;
        await coordinator.RefreshAsync();
        await coordinator.RefreshAsync();

        // Assert — an unchanged directory causes no further notifications.
        Assert.Equal(afterFirst, raised);
        Assert.Equal(VpnConnectionState.Off, coordinator.ConnectionState);
    }
}
