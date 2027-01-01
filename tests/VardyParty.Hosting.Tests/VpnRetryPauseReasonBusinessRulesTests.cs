using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#529: why a saved On's exit could not start stays on the status line for as long as the retry pause it
/// caused, and no longer.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    private const string LaterStartFailure = "tunnel failed to start a second time";

    [Fact]
    public async Task AfterTheRetryPause_TheNewTrysReasonReplacesTheOldOne_AndStaysThroughItsOwnPause()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await RigOnAnotherDevicesExit(time);
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var inTheFirstPause = rig.Sut.Status;
        rig.OnTunnelStart = _ => throw new InvalidOperationException(LaterStartFailure);
        time.Advance(VpnCoordinator.AutoStartRetry);

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(StartFailure, inTheFirstPause);
        Assert.Equal(LaterStartFailure, rig.Sut.Status);
    }

    [Fact]
    public async Task InTheRetryPause_WhenLocalServiceNoLongerHoldsAProfile_ThatIsSaidInstead()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit(new FakeTimeProvider());
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        rig.Service.HoldProfile(null!);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal("No WireGuard profile available from the local-service.", rig.Sut.Status);
    }
}
