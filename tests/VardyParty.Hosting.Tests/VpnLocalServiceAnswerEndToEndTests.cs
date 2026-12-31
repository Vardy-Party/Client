using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#485 end to end: the real coordinator and directory against a local-service over HTTP, in the order the
/// Android TV logged it. A self-test is out when the server moves; its result is dropped; the next one runs while
/// local-service holds the new profile with its VPN off.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AfterAServerMoveWithLocalServiceVpnOff_TheStatusStaysCorrect()
    {
        // Arrange
        var rig = NewRig();
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        var selfTest = new TaskCompletionSource();
        rig.Service.SelfTestGate = selfTest.Task;
        rig.Service.SelfTestReportsState = true;
        var asked = rig.Service.SelfTests;
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Service.SelfTests > asked);
        var attach = new TaskCompletionSource();
        rig.Service.EnableGate = attach.Task;
        var enables = rig.Service.EnablesAsked;
        var move = rig.Sut.SwitchServerAsync(RelayConf("192.0.2.71"), RelayConf("192.0.2.72"), () => true);
        await Until(() => rig.Service.EnablesAsked > enables && rig.Sut.IsRouteVerified);
        var phases = new List<VpnPhase>();
        rig.Sut.Changed += () => { lock (phases) phases.Add(rig.Sut.PhaseStatus.Phase); };

        // Act
        selfTest.SetResult();
        await Until(() => rig.Sut.Status.Contains("vpn is off", StringComparison.Ordinal)
            || rig.Sut.Status.Contains("vpn.enabled", StringComparison.Ordinal));
        attach.SetResult();
        var moved = await move;

        // Assert
        Assert.True(moved);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        lock (phases) Assert.DoesNotContain(VpnPhase.Failed, phases);
        // The moved exit is tested again; the line from the window is gone and this one is its OK.
        await Until(() => rig.Sut.Status.Contains("egress via VPN is OK", StringComparison.Ordinal));
        Assert.Contains("192.0.2.72", rig.Sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("vpn is off", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASelfTestAnsweringAfterTheServerMove_DoesNotLeaveVpnIsOffOnTheRow()
    {
        // Arrange — Diagnose is pressed while local-service holds the new profile with its VPN off; the reply is slow.
        var rig = NewRig();
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        rig.Service.SelfTestReportsState = true;
        var attach = new TaskCompletionSource();
        rig.Service.EnableGate = attach.Task;
        var enables = rig.Service.EnablesAsked;
        var move = rig.Sut.SwitchServerAsync(RelayConf("192.0.2.71"), RelayConf("192.0.2.72"), () => true);
        await Until(() => rig.Service.EnablesAsked > enables && rig.Sut.IsRouteVerified);
        var reply = new TaskCompletionSource();
        rig.Service.SelfTestGate = reply.Task;
        var asked = rig.Service.SelfTests;
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Service.SelfTests > asked);

        // Act
        attach.SetResult();
        var moved = await move;
        reply.SetResult();
        await Until(() => rig.Sut.Status.Contains("egress via VPN is OK", StringComparison.Ordinal)
            || rig.Sut.Status.Contains("vpn is off", StringComparison.Ordinal));

        // Assert — the row is about the exit that works now.
        Assert.True(moved);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Contains("192.0.2.72", rig.Sut.Status, StringComparison.Ordinal);
        Assert.DoesNotContain("vpn is off", rig.Sut.Status, StringComparison.Ordinal);
    }
}
