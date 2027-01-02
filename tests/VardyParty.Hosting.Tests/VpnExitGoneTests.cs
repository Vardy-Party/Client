using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#531: a device with Use VPN on and no profile of its own, on another device's exit, fetches that profile and
/// brings the VPN up itself when the exit goes away. Traffic is blocked until its own tunnel is up.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AnExitOnByDefault_ReportedOff_StartsThisDevicesTunnelWhileBlocked()
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false);
        IVpnDialer? whileStarting = null;
        rig.OnTunnelStart = _ => whileStarting = rig.Transport.CurrentDialer;
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.Equal([RelayConf("192.0.2.71")], rig.TunnelStarts);
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<RunningServerDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AnExitOnByDefault_WhoseClaimGoesStale_IsBlockedForTheGrace_ThenTakenOver()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false, time: time);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");

        // Act
        await rig.Sut.RefreshAsync();
        var duringTheGrace = rig.Transport.CurrentDialer;
        var startsDuringTheGrace = rig.TunnelStarts.Count;
        time.Advance(VpnCoordinator.StaleClaimGrace);
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<FailClosedDialer>(duringTheGrace);
        Assert.Equal(0, startsDuringTheGrace);
        Assert.Single(rig.TunnelStarts);
        Assert.True(rig.Service.ExitReady);
        Assert.True(rig.Sut.Enabled);
    }

    [Fact]
    public async Task ATakeoverOfAStaleClaim_ThatFails_WaitsOutTheRetryPause()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: true, time: time);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");
        await rig.Sut.RefreshAsync();
        time.Advance(VpnCoordinator.StaleClaimGrace);
        var attempts = 0;
        rig.OnTunnelStart = _ =>
        {
            attempts++;
            throw new InvalidOperationException(StartFailure);
        };

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var duringThePause = attempts;
        time.Advance(VpnCoordinator.AutoStartRetry);
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(1, duringThePause);
        Assert.Equal(2, attempts);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task ATunnelThatCannotBeStarted_AfterAReleasedClaim_IsStillTheStatusOnceTheExitIsBackOff()
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: true);
        rig.OnTunnelStart = _ => throw new InvalidOperationException(WireProxyHost.CouldNotBeStarted);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        rig.OnTunnelStart = null;
        rig.Service.ForgetProfile();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(WireProxyHost.CouldNotBeStarted, rig.Sut.Status);
    }

    /// <summary>
    /// This device holds no profile and is routed through another device's exit: on because the viewer saved On, or on
    /// by default with no saved choice.
    /// </summary>
    private async Task<Rig> RigWithoutAProfileOnAnotherDevicesExit(
        bool savedOn, TimeProvider? time = null, VpnPlatformProfile? platform = null)
    {
        var rig = NewRig(time, platform: platform);
        rig.Carries = _ => true;
        rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        rig.Service.RunByAnotherDevice("Famed Toucan", "192.0.2.30", 48800);
        if (savedOn)
        {
            await rig.Sut.SetEnabledAsync(true);
        }
        else
        {
            await rig.Sut.RefreshAsync();
        }

        Assert.True(rig.Sut.Enabled);
        Assert.Empty(rig.TunnelStarts);
        return rig;
    }
}
