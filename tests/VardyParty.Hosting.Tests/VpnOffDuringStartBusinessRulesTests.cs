using System;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#559: a hung tunnel start never holds up what the viewer does, and nothing leaks meanwhile.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task LeavingTheApp_WhileTheTunnelStartHangs_PausesBlockedWithoutWaiting()
    {
        // Arrange
        var rig = NewRig();
        var starting = HangTheStart();
        var on = rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        var start = await starting.Task.WaitAsync(Promptly);

        // Act
        await rig.Sut.SetForegroundAsync(false).WaitAsync(Promptly);
        await on.WaitAsync(Promptly);

        // Assert
        Assert.True(start.IsCancellationRequested);
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }
}
