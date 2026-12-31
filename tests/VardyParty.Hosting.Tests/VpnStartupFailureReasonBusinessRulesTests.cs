using System;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#489: why this device's VPN did not start is not replaced by local-service's self-test answer on its own.
/// The viewer can still ask for that answer. Uses the rig and the fake local-service of the profile switch.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AfterAFailedStart_RunningDiagnostics_StillReportsLocalServicesAnswer()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.SelfTestReportsState = true;
        await rig.Profiles.SaveAsync(RelayConf("192.0.2.71"));
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        await rig.Sut.SetEnabledAsync(true);
        var beforeAsking = rig.Sut.Status;

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Sut.Status.Contains("failed at vpn.enabled", StringComparison.Ordinal));

        // Assert
        Assert.Equal(StartFailure, beforeAsking);
        Assert.Equal(1, rig.Service.SelfTests);
    }
}
