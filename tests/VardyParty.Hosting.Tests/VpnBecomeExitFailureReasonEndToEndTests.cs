using System;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#502 end to end: the real coordinator and directory against a local-service over HTTP. This device is on
/// another device's exit, that claim is released, and this device's own tunnel will not start. Why it did not start
/// stays on the status line instead of local-service's self-test answer.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task BecomingTheExit_AfterTheOtherDeviceReleasedIt_KeepsWhyTheTunnelDidNotStart_ThroughTheNextPoll()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit();
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        var afterTheRelease = rig.Sut.Status;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(StartFailure, afterTheRelease);
        Assert.Equal(StartFailure, rig.Sut.Status);
        Assert.Equal(0, rig.Service.SelfTests);
    }

    /// <summary>This device has Use VPN on and its own profile, and is routed through another device's exit.</summary>
    private async Task<Rig> RigOnAnotherDevicesExit(TimeProvider? time = null)
    {
        var rig = NewRig(time);
        rig.Carries = _ => true;
        rig.Service.SelfTestReportsState = true;
        rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        rig.Service.RunByAnotherDevice("Famed Toucan", "192.0.2.30", 48800);
        await rig.Profiles.SaveAsync(RelayConf("192.0.2.71"));
        await rig.Sut.SetEnabledAsync(true);
        return rig;
    }
}
