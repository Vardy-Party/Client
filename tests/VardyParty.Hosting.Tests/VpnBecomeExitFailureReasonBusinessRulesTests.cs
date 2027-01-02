using System;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#502: after a failed become-exit the viewer can still ask for local-service's self-test answer.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AfterAFailedBecomeExit_RunningDiagnostics_StillReportsLocalServicesAnswer()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit();
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        var beforeAsking = rig.Sut.Status;

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await Until(() => rig.Sut.Status.Contains("failed at vpn.enabled", StringComparison.Ordinal));

        // Assert
        Assert.Equal(StartFailure, beforeAsking);
        Assert.Equal(1, rig.Service.SelfTests);
    }
}
