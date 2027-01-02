using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#531 end to end: the real coordinator, directory and client transport against a local-service over HTTP. The
/// exit this device is on by default is turned off; every connection is refused or goes through this device's own
/// tunnel, never direct.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task TheExitTurnedOff_RefusesConnectionsWhileTheTunnelWillNotStart_ThenCarriesThemOnItsOwn()
    {
        // Arrange
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false, time: time);
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        var whileDown = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));
        rig.OnTunnelStart = null;
        time.Advance(VpnCoordinator.AutoStartRetry);
        await rig.Sut.RefreshAsync();
        await using var connected = await rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None);

        // Assert
        Assert.IsType<IOException>(whileDown);
        Assert.IsType<RunningServerDialer>(rig.Transport.CurrentDialer);
        Assert.True(rig.Service.ExitReady);
    }
}
