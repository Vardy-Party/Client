using System;
using System.Linq;
using AutoFixture;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class VpnIndicatorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(1, "VPN on · +1", "VPN connected · shared with 1 other device")]
    [InlineData(3, "VPN on · +3", "VPN connected · shared with 3 other devices")]
    public void WithSharedClients_SaysHowManyOtherDevicesUseTheConnectedExit(int others, string expected, string expectedLong)
    {
        // Arrange
        var connected = VpnIndicator.Connected;

        // Act
        var shown = connected.WithSharedClients(others);

        // Assert
        Assert.Equal(expected, shown.Text);
        Assert.Equal(expectedLong, shown.LongText);
        Assert.True(shown.IsConnected);
    }

    [Theory]
    [InlineData(VpnConnectionState.Reconnecting)]
    [InlineData(VpnConnectionState.Off)]
    public void WithSharedClients_NeverDressesUpALookThatIsNotConnected(VpnConnectionState state)
    {
        // Arrange
        var indicator = VpnIndicator.From(state);

        // Act
        var shown = indicator.WithSharedClients(2);

        // Assert
        Assert.Equal(indicator, shown);
    }

    [Fact]
    public void WithSharedClients_LeavesTheConnectedTextAloneWhenNoOtherDeviceIsUsingIt()
    {
        // Arrange
        var connected = VpnIndicator.Connected;

        // Act
        var shown = connected.WithSharedClients(0);

        // Assert
        Assert.Equal(connected, shown);
    }

    [Theory]
    [InlineData(VpnConnectionState.Connected, VpnIndicatorKind.Connected)]
    [InlineData(VpnConnectionState.Reconnecting, VpnIndicatorKind.NotConnected)]
    [InlineData(VpnConnectionState.Off, VpnIndicatorKind.Off)]
    public void From_MapsEachCoordinatorStateToItsOwnLook(
        VpnConnectionState state, VpnIndicatorKind expected)
    {
        // Arrange
        // (the state is the only input)

        // Act
        var indicator = VpnIndicator.From(state);

        // Assert
        Assert.Equal(expected, indicator.Kind);
    }

    [Theory]
    [InlineData(VpnPhase.LoadingConfig, "VPN setting up", "VPN not connected · loading WireGuard config")]
    [InlineData(VpnPhase.BringingTunnelUp, "VPN connecting", "VPN not connected · bringing the tunnel up")]
    [InlineData(VpnPhase.HandshakeInitiated, "VPN handshake", "VPN not connected · handshake initiated")]
    [InlineData(VpnPhase.HandshakeComplete, "VPN handshake", "VPN not connected · handshake complete")]
    [InlineData(VpnPhase.VerifyingTraffic, "VPN verifying", "VPN not connected · verifying traffic")]
    public void From_WhileReconnecting_ShowsTheWireGuardStage(VpnPhase phase, string expected, string expectedLong)
    {
        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, new VpnPhaseStatus(phase));

        // Assert
        Assert.Equal(VpnIndicatorKind.NotConnected, indicator.Kind);
        Assert.Equal("⚠", indicator.Glyph);
        Assert.Equal(expected, indicator.Text);
        Assert.Equal(expectedLong, indicator.LongText);
    }

    [Fact]
    public void From_WhenAStageFailed_NamesTheStageAndAShortReasonWithoutTheProvider()
    {
        // Arrange
        var phase = new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated,
            "Mullvad relay did not answer the handshake within the time this device allows for it, after retries");

        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, phase);

        // Assert
        Assert.Equal("VPN failed", indicator.Text);
        Assert.StartsWith("VPN not connected · failed at handshake initiated: VPN relay did not answer", indicator.LongText, StringComparison.Ordinal);
        Assert.DoesNotContain("mullvad", indicator.LongText, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("…", indicator.LongText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(VpnPhase.VerifyingTraffic)]
    [InlineData(VpnPhase.HandshakeComplete)]
    public void From_ConnectedIsOnlyDrawnForAProvenRoute(VpnPhase phase)
    {
        // Act — a stage short of verified traffic never draws connected, whatever the phase
        var reconnecting = VpnIndicator.From(VpnConnectionState.Reconnecting, new VpnPhaseStatus(phase));
        var connected = VpnIndicator.From(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));

        // Assert
        Assert.Equal(VpnIndicatorKind.NotConnected, reconnecting.Kind);
        Assert.Equal(VpnIndicator.Connected, connected);
    }

    [Theory]
    [InlineData(VpnConnectionState.Connected, true)]
    [InlineData(VpnConnectionState.Reconnecting, false)]
    [InlineData(VpnConnectionState.Off, false)]
    public void IsConnected_IsTrueOnlyForTheConnectedState(VpnConnectionState state, bool expected)
    {
        // Arrange
        // (the state is the only input)

        // Act
        var connected = VpnIndicator.From(state).IsConnected;

        // Assert
        Assert.Equal(expected, connected);
    }

    [Fact]
    public void From_AnUndefinedState_NeverClaimsAConnection()
    {
        // Arrange
        var undefined = (VpnConnectionState)_fixture.Create<int>();
        Assert.False(Enum.IsDefined(undefined));

        // Act
        var indicator = VpnIndicator.From(undefined);

        // Assert
        Assert.False(indicator.IsConnected);
        Assert.True(indicator.IsNotConnected);
    }

    [Fact]
    public void From_Reconnecting_ReadsAsNotConnected()
    {
        // Arrange
        var state = VpnConnectionState.Reconnecting;

        // Act
        var indicator = VpnIndicator.From(state);

        // Assert
        Assert.True(indicator.IsNotConnected);
        Assert.Equal("VPN waiting", indicator.Text);
        Assert.Contains("not connected", indicator.LongText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Looks_DifferByGlyphAndWording_NotColourAlone()
    {
        // Arrange
        var looks = Enum.GetValues<VpnConnectionState>().Select(VpnIndicator.From).ToList();

        // Act
        var glyphs = looks.Select(l => l.Glyph).Distinct().Count();
        var texts = looks.Select(l => l.Text).Distinct().Count();

        // Assert
        Assert.Equal(looks.Count, glyphs);
        Assert.Equal(looks.Count, texts);
    }

    // ---------- Client#216: short chip text, no exit identity, remote-exit icon ----------

    [Fact]
    public void Connected_And_Off_And_Waiting_HaveTheApprovedChipStrings()
    {
        // Arrange
        // (the approved table)

        // Act
        var texts = new[]
        {
            VpnIndicator.Connected.Text,
            VpnIndicator.NotConnected.Text,
            VpnIndicator.Off.Text,
        };

        // Assert
        Assert.Equal(new[] { "VPN on", "VPN waiting", "VPN off" }, texts);
    }

    [Theory]
    [InlineData(VpnPhase.LoadingConfig)]
    [InlineData(VpnPhase.BringingTunnelUp)]
    [InlineData(VpnPhase.HandshakeInitiated)]
    [InlineData(VpnPhase.HandshakeComplete)]
    [InlineData(VpnPhase.VerifyingTraffic)]
    [InlineData(VpnPhase.Failed)]
    public void EveryChipText_IsAtMostEighteenCharacters_WhateverTheStageDeviceOrReason(VpnPhase phase)
    {
        // Arrange
        var longDevice = new string('X', 80);
        var longReason = new string('r', 200);
        var status = new VpnPhaseStatus(phase, VpnPhase.HandshakeInitiated, longReason, longDevice);

        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, status);
        var shared = VpnIndicator.Connected.WithSharedClients(25);

        // Assert
        Assert.True(indicator.Text.Length <= VpnIndicator.ChipMaxLength, indicator.Text);
        Assert.True(shared.Text.Length <= VpnIndicator.ChipMaxLength, shared.Text);
        Assert.DoesNotContain("X", indicator.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(longDevice, indicator.LongText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheExitDeviceName_IsNeverInTheChipTextOrTheLongText()
    {
        // Arrange
        var device = _fixture.Create<string>();
        var status = new VpnPhaseStatus(VpnPhase.HandshakeComplete, ExitDevice: device);

        // Act
        var indicator = VpnIndicator.From(VpnConnectionState.Reconnecting, status);

        // Assert
        Assert.DoesNotContain(device, indicator.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(device, indicator.LongText, StringComparison.Ordinal);
    }

    [Fact]
    public void UsesRemoteExit_IsSetOnlyWhenAnotherDevicesExitIsInUse()
    {
        // Arrange
        var remote = new VpnPhaseStatus(VpnPhase.BringingTunnelUp, ExitDevice: "Some Device");
        var local = new VpnPhaseStatus(VpnPhase.BringingTunnelUp);

        // Act
        var remoteChip = VpnIndicator.From(VpnConnectionState.Reconnecting, remote);
        var localChip = VpnIndicator.From(VpnConnectionState.Reconnecting, local);
        var connectedRemote = VpnIndicator.Connected.WithRemoteExit(true);
        var off = VpnIndicator.Off.WithRemoteExit(true);

        // Assert
        Assert.True(remoteChip.UsesRemoteExit);
        Assert.False(localChip.UsesRemoteExit);
        Assert.True(connectedRemote.UsesRemoteExit);
        Assert.False(off.UsesRemoteExit);
    }

    [Fact]
    public void WithRemoteExit_SaysSoInTheLongTextForScreenReaders_AndTakesItBackOff()
    {
        // Arrange
        var phase = new VpnPhaseStatus(VpnPhase.BringingTunnelUp, ExitDevice: "Some Device");

        // Act
        var connected = VpnIndicator.Connected.WithRemoteExit(true);
        var shared = VpnIndicator.Connected.WithSharedClients(2).WithRemoteExit(true);
        var staged = VpnIndicator.From(VpnConnectionState.Reconnecting, phase);
        var back = connected.WithRemoteExit(false);
        var off = VpnIndicator.Off.WithRemoteExit(true);

        // Assert
        Assert.EndsWith(VpnIndicator.RemoteExitLongText, connected.LongText, StringComparison.Ordinal);
        Assert.Contains("another device's VPN exit", shared.LongText, StringComparison.Ordinal);
        Assert.EndsWith(VpnIndicator.RemoteExitLongText, staged.LongText, StringComparison.Ordinal);
        Assert.DoesNotContain("Some Device", staged.LongText, StringComparison.Ordinal);
        Assert.Equal(VpnIndicator.Connected.LongText, back.LongText);
        Assert.Equal(VpnIndicator.Off.LongText, off.LongText);
    }
}
