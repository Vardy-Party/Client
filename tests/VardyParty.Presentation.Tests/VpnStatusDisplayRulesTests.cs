using System;
using System.Linq;
using VardyParty.Ports;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Business rules for how every client (Android, Windows, Linux share HomeView) shows VPN
/// status, for its own tunnel and for another device's exit: the shared WireGuard stages,
/// connected only when this device's route is proven, and never the provider's name.
/// </summary>
public class VpnStatusDisplayRulesTests
{
    [Theory]
    [InlineData(VpnPhase.LoadingConfig, "VPN not connected · loading WireGuard config")]
    [InlineData(VpnPhase.BringingTunnelUp, "VPN not connected · bringing the tunnel up")]
    [InlineData(VpnPhase.HandshakeInitiated, "VPN not connected · handshake initiated")]
    [InlineData(VpnPhase.HandshakeComplete, "VPN not connected · handshake complete")]
    [InlineData(VpnPhase.VerifyingTraffic, "VPN not connected · verifying traffic")]
    public void LocalTunnel_ShowsEachWireGuardStage(VpnPhase phase, string expected)
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, new VpnPhaseStatus(phase));

        // Assert
        Assert.Equal(expected, indicator.LongText);
        Assert.True(indicator.IsNotConnected);
        Assert.False(indicator.UsesRemoteExit);
    }

    [Theory]
    [InlineData(VpnPhase.HandshakeInitiated, "VPN not connected · handshake initiated")]
    [InlineData(VpnPhase.VerifyingTraffic, "VPN not connected · verifying traffic")]
    public void RemoteExit_ShowsTheStageWithTheRemoteExitIconAndNeverTheDeviceName(VpnPhase phase, string expected)
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, new VpnPhaseStatus(phase, ExitDevice: "Good Eel"));

        // Assert
        Assert.Equal(expected + VpnIndicator.RemoteExitLongText, indicator.LongText);
        Assert.True(indicator.UsesRemoteExit);
        Assert.DoesNotContain("Good Eel", indicator.Text + indicator.LongText, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoteExit_Failure_SaysWhichStageFailed_NotWhichDevice()
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(
            VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, "no handshake reply", "Good Eel"));

        // Assert
        Assert.Equal("VPN failed", indicator.Text);
        Assert.Equal("VPN not connected · failed at handshake initiated: no handshake reply" + VpnIndicator.RemoteExitLongText, indicator.LongText);
        Assert.True(indicator.UsesRemoteExit);
    }

    [Theory]
    [InlineData(VpnConnectionState.Reconnecting)]
    [InlineData(VpnConnectionState.Off)]
    public void NeverConnected_UnlessTheStateIs_EvenWhenTheExitSaysConnected(VpnConnectionState state)
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(state, new VpnPhaseStatus(VpnPhase.Connected, ExitDevice: "Good Eel"));

        // Assert
        Assert.False(indicator.IsConnected);
    }

    [Fact]
    public void Connected_OnlyForAProvenRoute()
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.HandshakeInitiated));

        // Assert
        Assert.True(indicator.IsConnected);
        Assert.Equal("VPN on", indicator.Text);
        Assert.Equal("VPN connected", indicator.LongText);
    }

    [Theory]
    [InlineData("Mullvad handshake timed out", null)]
    [InlineData("timeout", "Mullvad TV")]
    [InlineData("MULLVAD relay fr-mrs-wg-001 refused", "mullvad-exit")]
    public void NoProviderName_InReasonsOrDeviceNames(string reason, string? device)
    {
        // Arrange
        // Act
        var indicator = VpnIndicator.From(
            VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, reason, device));

        // Assert
        Assert.DoesNotContain("mullvad", indicator.Text + indicator.LongText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FindStreamsCount_ShowsPagesThatWereTheSameStream()
    {
        // Arrange
        // Act
        var withSameStream = StreamResolveOverlayProgress.FormatCountLabel(12, 1, 66, indeterminate: false, sameStreamPages: 2);
        var withoutSameStream = StreamResolveOverlayProgress.FormatCountLabel(12, 1, 66, indeterminate: false);

        // Assert
        Assert.Equal("66 total • 12 tested • 1 healthy (+2 same stream)", withSameStream);
        Assert.Equal("66 total • 12 tested • 1 healthy", withoutSameStream);
    }
}
