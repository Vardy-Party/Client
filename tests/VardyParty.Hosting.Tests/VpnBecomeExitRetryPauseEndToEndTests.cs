using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#532 end to end: the real coordinator, directory and client transport against a local-service over HTTP.
/// This device is on another device's exit, that claim is released, and this device's own tunnel will not start.
/// The polls that follow leave the tunnel alone, and traffic stays blocked.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AFailedBecomeExit_IsNotTriedAgainByTheNextPolls_AndTrafficStaysBlocked()
    {
        // Arrange
        var rig = await RigOnAnotherDevicesExit(new FakeTimeProvider());
        var tries = 0;
        rig.OnTunnelStart = _ =>
        {
            tries++;
            throw new InvalidOperationException(StartFailure);
        };
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.Equal(1, tries);
        Assert.Equal(StartFailure, rig.Sut.Status);
        Assert.IsType<IOException>(connect);
        Assert.True(rig.Transport.IsActive);
    }
}
