using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#485: local-service saying its own VPN is off (or its own exit is not up) is about local-service. It never
/// marks this device's proven tunnel as failed. Uses the rig and the fake local-service of the profile switch.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task WhileAServerMoveAttaches_LocalServiceSayingItsVpnIsOff_LeavesTheProvenTunnelConnected()
    {
        // Arrange — the new tunnel carries traffic; local-service holds the new profile and is not enabled yet.
        var (rig, attach, move) = await RigWithAMoveHeldAtTheAttach();

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Sut.Status.Contains("vpn.enabled", StringComparison.Ordinal)
            || rig.Sut.Status.Contains("vpn is off", StringComparison.Ordinal));

        // Assert
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(VpnPhase.Connected, rig.Sut.PhaseStatus.Phase);
        Assert.StartsWith("VPN is on (this device). local-service reports: ", rig.Sut.Status, StringComparison.Ordinal);
        attach.SetResult();
        Assert.True(await move);
    }

    [Fact]
    public async Task ADeviceWithNoTunnelOfItsOwn_ReportsLocalServicesAnswer_WithoutSayingItIsOn()
    {
        // Arrange — Use VPN is on and nothing has been started or adopted here.
        var preferences = new InMemoryVpnUsePreferencesStore();
        preferences.SaveUseVpn(true);
        var rig = NewRig(preferences: preferences);
        rig.Sut.State.Conf = RelayConf("192.0.2.71");
        rig.Service.SelfTestReportsState = true;

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Sut.Status.Contains("failed at vpn.enabled", StringComparison.Ordinal));

        // Assert
        Assert.StartsWith("local-service reports: ", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeviceOnAnotherDevicesExit_IsStillMarkedFailed_WhenLocalServiceSaysItsVpnIsOff()
    {
        // Arrange — this device's traffic goes through that exit, so local-service's answer is about its path.
        var rig = NewRig();
        rig.Carries = _ => true;
        rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        rig.Service.RunByAnotherDevice("Famed Toucan", "192.0.2.30", 48800);
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        rig.Sut.MarkRouteVerified(); // a dial got through that exit
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        rig.Service.SelfTestReportsState = true;
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Sut.Status.Contains("failed at vpn.enabled", StringComparison.Ordinal));

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task AnAnswerAskedDuringAMove_ThatArrivesAfterTheAttach_IsDroppedAndAskedAgain()
    {
        // Arrange — the run starts inside the move window and its answer is held until the move has finished.
        var (rig, attach, move) = await RigWithAMoveHeldAtTheAttach();
        var answer = new TaskCompletionSource();
        rig.Service.SelfTestGate = answer.Task;
        var asked = rig.Service.SelfTests;
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Service.SelfTests > asked);
        attach.SetResult();
        Assert.True(await move);
        var seen = new List<string>();
        rig.Sut.Changed += () => { lock (seen) seen.Add(rig.Sut.Status); };

        // Act
        answer.SetResult();
        await Until(() => rig.Sut.Status.Contains("egress via VPN is OK", StringComparison.Ordinal)
            || rig.Sut.Status.Contains("vpn is off", StringComparison.Ordinal));

        // Assert
        lock (seen) Assert.DoesNotContain(seen, s => s.Contains("vpn is off", StringComparison.Ordinal));
        Assert.Contains("egress via VPN is OK", rig.Sut.Status, StringComparison.Ordinal);
        Assert.Equal(asked + 2, rig.Service.SelfTests);
    }

    /// <summary>This device is the exit, then moves server; <c>/vpn/enable</c> is held until the source is set.</summary>
    private async Task<(Rig Rig, TaskCompletionSource Attach, Task<bool> Move)> RigWithAMoveHeldAtTheAttach()
    {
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
        return (rig, attach, move);
    }
}
