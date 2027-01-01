using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#528: with Use VPN saved on, becoming the exit never opens a direct route, whether the claim was
/// released or went stale, and turning Use VPN off still goes direct at once.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task TakingOverAStaleClaim_KeepsTrafficBlocked_WhileThisDevicesTunnelStarts()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await RigOnAnotherDevicesExit(time);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");
        await rig.Sut.RefreshAsync();
        time.Advance(VpnCoordinator.StaleClaimGrace);
        IVpnDialer? whileStarting = null;
        rig.OnTunnelStart = _ =>
        {
            whileStarting = rig.Transport.CurrentDialer;
            throw new InvalidOperationException(StartFailure);
        };

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task TurningUseVpnOff_AfterAFailedBecomeExit_GoesDirect()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit();
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        var afterTheFailure = rig.Transport.CurrentDialer;

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.IsType<FailClosedDialer>(afterTheFailure);
        Assert.Null(rig.Transport.CurrentDialer);
    }
}
