using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#528 end to end: the real coordinator, directory and client transport against a local-service over HTTP.
/// This device is on another device's exit, that claim is released, and this device's own tunnel will not start.
/// A connection made before the next poll is refused, never sent direct.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AFailedBecomeExit_RefusesConnections_DuringTheStartAndBeforeTheNextPoll()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit();
        IVpnDialer? whileStarting = null;
        rig.OnTunnelStart = _ =>
        {
            whileStarting = rig.Transport.CurrentDialer;
            throw new InvalidOperationException(StartFailure);
        };
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }

    [Fact]
    public async Task BecomingTheExit_ThatSucceeds_IsBlockedUntilThisDevicesTunnelIsTheRoute()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit();
        IVpnDialer? whileStarting = null;
        rig.OnTunnelStart = _ => whileStarting = rig.Transport.CurrentDialer;
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.IsType<RunningServerDialer>(rig.Transport.CurrentDialer);
        Assert.True(rig.Service.ExitReady);
    }
}
