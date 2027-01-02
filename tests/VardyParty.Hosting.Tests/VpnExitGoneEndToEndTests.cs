using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Ports;
using Microsoft.Extensions.Time.Testing;
using Moq;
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
        var time = new FakeTimeProvider();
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

    [Fact]
    public async Task TheExitTurnedOff_WithARecommendedServerAndNothingCarrying_RefusesEveryConnection()
    {
        // Arrange
        var (rig, time, settled) = await RigWithARecommendedServer();
        rig.Carries = _ => false;
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await SettleAsync(rig, time, settled);
        await PollPastTheGrace(rig, time);
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }

    [Fact]
    public async Task TheExitTurnedOffWhileInTheBackground_RefusesConnectionsAfterReturn()
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false, platform: VpnPlatformProfile.Android);
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.TurnOff();
        rig.OnTunnelStart = _ => throw new InvalidOperationException(WireProxyHost.CouldNotBeStarted);

        // Act
        await rig.Sut.SetForegroundAsync(true);
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }


    [Fact]
    public async Task AnExitThatPausedAsAnotherDeviceClaimed_RefusesConnectionsAfterReturn()
    {
        // Arrange
        var rig = await RigAsExitOnByDefault(VpnPlatformProfile.Android);
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");

        // Act
        await rig.Sut.SetForegroundAsync(true);
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }


    [Theory]
    [InlineData("stopped")]
    [InlineData("restarting")]
    [InlineData("reproving")]
    public async Task ABlockedExitThatPausedAsAnotherDeviceClaimed_RefusesConnectionsAfterReturn(string reset)
    {
        // Arrange
        var rig = await RigAsExitOnByDefault(VpnPlatformProfile.Android);
        await ResetTheRoute(rig, reset);
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");

        // Act
        await rig.Sut.SetForegroundAsync(true);
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }

}
