using System;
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
}
