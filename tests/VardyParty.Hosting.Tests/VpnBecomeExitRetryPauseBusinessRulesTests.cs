using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#532: a start that failed after another device's claim was released waits the retry pause, like any other
/// failed start. The pause holds back this device's tunnel only: another device's exit is still used at once.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AfterAFailedBecomeExit_TheTunnelIsTriedAgainOnlyWhenTheRetryPauseIsOver()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await RigOnAnotherDevicesExit(time);
        var tries = 0;
        rig.OnTunnelStart = _ =>
        {
            tries++;
            throw new InvalidOperationException(StartFailure);
        };
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        time.Advance(VpnCoordinator.AutoStartRetry - TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        var inThePause = tries;
        time.Advance(TimeSpan.FromSeconds(1));

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(1, inThePause);
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task InThePauseAfterAFailedBecomeExit_AnotherDevicesExitIsUsedAtOnce()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit(new FakeTimeProvider());
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        rig.Service.RunByAnotherDevice("Famed Toucan", "192.0.2.30", 48800);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<RemoteExitProxyDialer>(rig.Transport.CurrentDialer);
        Assert.True(rig.Sut.Enabled);
    }
}
