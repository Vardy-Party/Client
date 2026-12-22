using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Time.Testing;
using VardyParty.Ports;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Business rules for how the chip shows WireGuard stages (Jon, 6 Dec 2026: build 295 jumped from
/// "bringing the tunnel up" straight to "connected"). Each stage is shown in order for at least
/// <see cref="VpnStageDisplay.MinimumDwell"/>, for this device's tunnel and for another device's exit;
/// connected only after verifying traffic and only while the coordinator says connected.
/// </summary>
public sealed class VpnStageDisplayTests
{
    private static readonly string[] LocalSequence =
    [
        "VPN setting up",
        "VPN connecting",
        "VPN handshake", // handshake initiated and complete share one chip text
        "VPN verifying",
        "VPN on",
    ];

    private static List<string> Walk(VpnStageDisplay display, FakeTimeProvider time, VpnConnectionState state, VpnPhaseStatus phase, int steps)
    {
        var seen = new List<string>();
        for (var i = 0; i < steps; i++)
        {
            var text = display.Update(state, phase).Text;
            if (seen.Count == 0 || seen[^1] != text)
            {
                seen.Add(text);
            }

            time.Advance(VpnStageDisplay.MinimumDwell);
        }

        return seen;
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public void LocalTunnel_JumpingStraightToConnected_ShowsEveryStageInOrder()
    {
        // Arrange — the chip was drawn while off; the coordinator then reports connected at once.
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Off, new VpnPhaseStatus(VpnPhase.Off));

        // Act
        var seen = Walk(display, time, VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected), 8);

        // Assert
        Assert.Equal(LocalSequence, seen);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public void EachStage_StaysOnScreenForTheMinimumDwell()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Off, new VpnPhaseStatus(VpnPhase.Off));
        var first = display.Update(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));

        // Act — just short of the dwell: still the same stage, and a next step is scheduled.
        time.Advance(VpnStageDisplay.MinimumDwell - TimeSpan.FromMilliseconds(1));
        var early = display.Update(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));

        // Assert
        Assert.Equal(first, early);
        Assert.Equal(TimeSpan.FromMilliseconds(1), display.NextStepIn);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-03")]
    public void RemoteExit_StagesAreShownInOrder_WithTheRemoteExitIconAndNoDeviceName()
    {
        // Arrange — Windows plays through the TV's exit; the TV reports handshake complete.
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Off, new VpnPhaseStatus(VpnPhase.Off));

        // Act
        var seen = Walk(display, time, VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.HandshakeComplete, ExitDevice: "Good Eel"), 6);

        // Assert
        Assert.Equal(
            ["VPN setting up", "VPN connecting", "VPN handshake"],
            seen);
        Assert.All(seen, t => Assert.DoesNotContain("Good Eel", t, StringComparison.Ordinal));
        Assert.True(display.Update(VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.HandshakeComplete, ExitDevice: "Good Eel")).UsesRemoteExit);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-03")]
    public void RemoteExitReportingConnected_IsNeverDrawnConnectedUntilThisDevicesStateIs()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);

        // Act
        var seen = Walk(display, time, VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.Connected, ExitDevice: "Good Eel"), 10);

        // Assert
        Assert.DoesNotContain(seen, t => t == "VPN on");
        Assert.Equal("VPN verifying", seen[^1]);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public void Failure_IsShownAtOnce_WithTheStageItFailedAt()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Reconnecting, new VpnPhaseStatus(VpnPhase.BringingTunnelUp));

        // Act — no time passes.
        var chip = display.Update(VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, "no handshake response"));

        // Assert
        Assert.Equal("VPN failed", chip.Text);
        Assert.Equal("VPN not connected · failed at handshake initiated: no handshake response", chip.LongText);
        Assert.False(chip.IsConnected);
    }

    [Fact]
    [Trait("Protocol", "CLI-ST-01")]
    public void Reconnect_StepBackIsShownAtOnce()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));

        // Act
        var chip = display.Update(VpnConnectionState.Reconnecting, new VpnPhaseStatus(VpnPhase.BringingTunnelUp));

        // Assert
        Assert.Equal("VPN connecting", chip.Text);
        Assert.Equal("VPN not connected · bringing the tunnel up", chip.LongText);
    }

    [Fact]
    public void FirstDraw_ShowsTheCurrentStateAsItIs()
    {
        // Arrange — the page opens while VPN is already connected: nothing to catch up on.
        var display = new VpnStageDisplay(new FakeTimeProvider());

        // Act
        var chip = display.Update(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));

        // Assert
        Assert.True(chip.IsConnected);
        Assert.Null(display.NextStepIn);
    }

    [Fact]
    [Trait("Protocol", "CLI-UI-01")]
    public void NoStageText_EverNamesTheVpnProvider()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Off, new VpnPhaseStatus(VpnPhase.Off));

        // Act
        var seen = Walk(display, time, VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.VerifyingTraffic, ExitDevice: "Mullvad Good Eel"), 8);
        seen.Add(display.Update(VpnConnectionState.Reconnecting,
            new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, "mullvad relay down", "Mullvad Good Eel")).Text);

        // Assert
        Assert.All(seen, t => Assert.DoesNotContain("mullvad", t, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SharedStageTexts_StillStepThroughEveryPhase_OnlyTheTextRepeats()
    {
        // Arrange — handshake initiated and handshake complete draw the same chip text.
        var time = new FakeTimeProvider();
        var display = new VpnStageDisplay(time);
        display.Update(VpnConnectionState.Off, new VpnPhaseStatus(VpnPhase.Off));
        var phases = new List<VpnPhase>();

        // Act
        for (var i = 0; i < 8; i++)
        {
            display.Update(VpnConnectionState.Connected, new VpnPhaseStatus(VpnPhase.Connected));
            if (phases.Count == 0 || phases[^1] != display.Shown.Phase)
            {
                phases.Add(display.Shown.Phase);
            }

            time.Advance(VpnStageDisplay.MinimumDwell);
        }

        // Assert
        Assert.Equal(
            [VpnPhase.LoadingConfig, VpnPhase.BringingTunnelUp, VpnPhase.HandshakeInitiated, VpnPhase.HandshakeComplete, VpnPhase.VerifyingTraffic, VpnPhase.Connected],
            phases);
    }
}
