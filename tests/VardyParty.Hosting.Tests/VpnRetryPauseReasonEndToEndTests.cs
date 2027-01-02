using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#529 end to end: the real coordinator and directory against a local-service over HTTP. This device is on
/// another device's exit, that claim is released, and this device's own tunnel will not start. Why it did not start
/// stays on the status line on the polls that wait out the retry pause.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task BecomingTheExit_WhenTheRetryAlsoFails_KeepsWhyWhileTheRetryPauseIsWaitedOut()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit(new FakeTimeProvider());
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(StartFailure, rig.Sut.Status);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }
}
