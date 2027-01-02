using System;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#559: a hung tunnel start never holds up what the viewer does, and leaves nothing half done.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task LeavingTheApp_WhileAPickedProfileIsStarting_KeepsThePick_AndStartsItOnReturn()
    {
        // Arrange
        var rig = NewRig();
        var starting = HangTheStart(rig, start => start == 1);
        var on = rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        var start = await starting.Task.WaitAsync(Promptly);

        // Act
        await rig.Sut.SetForegroundAsync(false).WaitAsync(Promptly);
        await on.WaitAsync(Promptly);
        var paused = rig.Transport.CurrentDialer;
        var saved = await rig.Profiles.LoadAsync(CancellationToken.None);
        await rig.Sut.SetForegroundAsync(true).WaitAsync(Promptly);

        // Assert
        Assert.True(start.IsCancellationRequested);
        Assert.IsType<FailClosedDialer>(paused);
        Assert.Equal(Conf("Famed Toucan"), saved);
        Assert.Equal([Conf("Famed Toucan"), Conf("Famed Toucan")], rig.TunnelStarts);
    }

    [Theory]
    [InlineData(false)] // Use VPN off
    [InlineData(true)] // the app goes to the background
    public async Task GivingUpASwitch_ReleasesThisDevicesClaim(bool background)
    {
        // Arrange: this device is the attached exit and is switching profiles.
        var rig = NewRig();
        var starting = HangTheStart(rig, start => start == 2);
        await rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        var attached = rig.Service.Enabled;
        var change = rig.Sut.SupplyProfileAsync(Conf("First Possum"));
        await starting.Task.WaitAsync(Promptly);

        // Act
        await (background ? rig.Sut.SetForegroundAsync(false) : rig.Sut.SetEnabledAsync(false)).WaitAsync(Promptly);
        await change.WaitAsync(Promptly);

        // Assert
        Assert.True(attached);
        Assert.False(rig.Service.Enabled);
        Assert.Equal(Conf("First Possum"), await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivingUpARollback_LeavesTheProvenServerAsTheOneToStart(bool background)
    {
        // Arrange: the new server carries nothing, and the start that goes back to the old one hangs.
        var rig = NewRig();
        var proven = RelayConf("192.0.2.71");
        var moved = RelayConf("192.0.2.72");
        rig.Carries = conf => conf == proven;
        var starting = HangTheStart(rig, start => start == 3);
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(1);
        await rig.Sut.SupplyProfileAsync(proven);
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        var move = rig.Sut.SwitchServerAsync(proven, moved, () => true);
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await (background ? rig.Sut.SetForegroundAsync(false) : rig.Sut.SetEnabledAsync(false)).WaitAsync(Promptly);
        await move.WaitAsync(Promptly);
        var saved = await rig.Profiles.LoadAsync(CancellationToken.None);
        await (background ? rig.Sut.SetForegroundAsync(true) : rig.Sut.SetEnabledAsync(true)).WaitAsync(Promptly);

        // Assert
        Assert.Equal(proven, saved);
        Assert.Equal(proven, rig.TunnelStarts[^1]);
        Assert.Equal(4, rig.TunnelStarts.Count);
    }

    [Fact]
    public async Task LeavingTheApp_DuringTheAutomaticFirstStart_LeavesUseVpnOffForAViewerWhoNeverChose()
    {
        // Arrange: the first start hangs and every later one fails.
        var rig = NewRig();
        rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        await rig.Profiles.SaveAsync(RelayConf("192.0.2.71"));
        var starting = HangTheStart(rig, start => start == 1, start => start > 1);
        var poll = rig.Sut.RefreshAsync();
        await starting.Task.WaitAsync(Promptly);

        // Act
        await rig.Sut.SetForegroundAsync(false).WaitAsync(Promptly);
        await poll.WaitAsync(Promptly);
        await rig.Sut.SetForegroundAsync(true).WaitAsync(Promptly);
        var startsOnReturn = rig.TunnelStarts.Count;
        await rig.Sut.RefreshAsync().WaitAsync(Promptly);

        // Assert: a chosen On would have resumed, and would stay on and blocked when that start failed.
        Assert.Equal(1, startsOnReturn);
        Assert.False(rig.Sut.WantsVpn, $"enabled={rig.Sut.Enabled} dialer={rig.Transport.CurrentDialer?.GetType().Name} status={rig.Sut.Status} starts={rig.TunnelStarts.Count}");
        Assert.False(rig.Sut.Enabled);
    }
}
