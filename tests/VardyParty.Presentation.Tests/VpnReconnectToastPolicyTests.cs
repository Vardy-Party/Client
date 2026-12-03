using System.Collections.Generic;
using AutoFixture;
using Moq;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class VpnReconnectToastPolicyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private Mock<IVpnCoordinator> CreateCoordinator(VpnConnectionState state)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        return vpn;
    }

    private static void Move(Mock<IVpnCoordinator> vpn, VpnConnectionState state)
    {
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        vpn.Raise(v => v.Changed += null);
    }

    [Theory]
    [InlineData(true, VpnConnectionState.Reconnecting, true)]
    [InlineData(true, VpnConnectionState.Connected, false)]
    [InlineData(true, VpnConnectionState.Off, false)]
    [InlineData(false, VpnConnectionState.Reconnecting, false)]
    [InlineData(false, VpnConnectionState.Connected, false)]
    [InlineData(false, VpnConnectionState.Off, false)]
    public void IsVisible_OnlyWhileAStreamPlaysAndTheVpnIsReconnecting(
        bool playing, VpnConnectionState state, bool expected)
    {
        // Arrange
        var vpn = CreateCoordinator(state);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        sut.IsPlaybackActive = playing;

        // Act
        var visible = sut.IsVisible;

        // Assert
        Assert.Equal(expected, visible);
        Assert.Equal(expected, sut.BlocksOtherToasts);
    }

    [Fact]
    public void Constructor_ReadsTheCoordinatorState_SoAPlayerOpenedMidReconnectShowsTheToast()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Reconnecting);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);

        // Act
        sut.IsPlaybackActive = true;

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.VpnState);
        Assert.True(sut.IsVisible);
    }

    [Fact]
    public void IsVisible_StaysUpUntilConnected_WithNoTimeout()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Connected);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        sut.IsPlaybackActive = true;

        // Act
        Move(vpn, VpnConnectionState.Reconnecting);
        var whileReconnecting = sut.IsVisible;
        Move(vpn, VpnConnectionState.Reconnecting);
        var stillReconnecting = sut.IsVisible;
        Move(vpn, VpnConnectionState.Connected);
        var afterConnected = sut.IsVisible;

        // Assert
        Assert.True(whileReconnecting);
        Assert.True(stillReconnecting);
        Assert.False(afterConnected);
    }

    [Fact]
    public void IsVisible_HidesAtOnce_WhenTheVpnIsTurnedOff()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Reconnecting);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        sut.IsPlaybackActive = true;
        Assert.True(sut.IsVisible);

        // Act
        Move(vpn, VpnConnectionState.Off);

        // Assert
        Assert.False(sut.IsVisible);
        Assert.False(sut.BlocksOtherToasts);
    }

    [Fact]
    public void IsVisible_HidesAtOnce_WhenThePlayerCloses()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Reconnecting);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        sut.IsPlaybackActive = true;
        Assert.True(sut.IsVisible);

        // Act
        sut.IsPlaybackActive = false;

        // Assert
        Assert.False(sut.IsVisible);
        Assert.False(sut.BlocksOtherToasts);
    }

    [Fact]
    public void VisibilityChanged_RaisesOncePerTransition_NotPerUpdate()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Connected);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        var seen = new List<bool>();
        sut.VisibilityChanged += () => seen.Add(sut.IsVisible);

        // Act
        sut.IsPlaybackActive = true;
        Move(vpn, VpnConnectionState.Reconnecting);
        Move(vpn, VpnConnectionState.Reconnecting);
        sut.IsPlaybackActive = true;
        Move(vpn, VpnConnectionState.Connected);
        Move(vpn, VpnConnectionState.Off);

        // Assert
        Assert.Equal(new[] { true, false }, seen);
    }

    [Fact]
    public void VisibilityChanged_NotRaisedForTransitionsThatDoNotChangeVisibility()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Connected);
        using var sut = new VpnReconnectToastPolicy(vpn.Object);
        var raised = 0;
        sut.VisibilityChanged += () => raised++;

        // Act (home board: nothing playing, so Reconnecting is the banner's job)
        Move(vpn, VpnConnectionState.Reconnecting);
        Move(vpn, VpnConnectionState.Connected);

        // Assert
        Assert.Equal(0, raised);
        Assert.False(sut.IsVisible);
    }

    [Fact]
    public void Dispose_StopsFollowingTheCoordinator()
    {
        // Arrange
        var vpn = CreateCoordinator(VpnConnectionState.Connected);
        var sut = new VpnReconnectToastPolicy(vpn.Object);
        sut.IsPlaybackActive = true;

        // Act
        sut.Dispose();
        Move(vpn, VpnConnectionState.Reconnecting);

        // Assert
        Assert.False(sut.IsVisible);
        vpn.VerifyRemove(v => v.Changed -= It.IsAny<System.Action>(), Times.Once);
    }

    [Fact]
    public void WithoutACoordinator_NeverShowsTheToast()
    {
        // Arrange
        using var sut = new VpnReconnectToastPolicy();

        // Act
        sut.IsPlaybackActive = true;

        // Assert
        Assert.False(sut.IsVisible);
        Assert.Equal(VpnConnectionState.Off, sut.VpnState);
    }

    [Fact]
    public void Text_IsOneSharedString()
    {
        // Arrange
        var expected = "VPN reconnecting…";

        // Act
        var text = VpnReconnectToastPolicy.Text;

        // Assert
        Assert.Equal(expected, text);
    }
}
