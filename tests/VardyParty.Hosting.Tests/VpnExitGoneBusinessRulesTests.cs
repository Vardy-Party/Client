using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#531, the rule: with Use VPN on, an exit that goes away never sends this device direct. It brings its own
/// tunnel up, or stays blocked and says why. Holds on every shipped head; a head with no tunnel program stays blocked.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    public static TheoryData<string, bool> HeadsThatRunATunnel()
    {
        var data = new TheoryData<string, bool>();
        foreach (var platform in VpnPlatformProfile.All.Where(head => head.CanSupply))
        {
            data.Add(platform.Name, true);
            data.Add(platform.Name, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(HeadsThatRunATunnel))]
    public async Task EveryHeadThatRunsATunnel_TakesOverAnExitReportedOff(string head, bool savedOn)
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn, platform: VpnPlatformProfile.FromName(head));
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.True(rig.Sut.Enabled);
        Assert.True(rig.Service.ExitReady);
        Assert.IsType<RunningServerDialer>(rig.Transport.CurrentDialer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeadWithNoTunnelProgram_StaysBlocked_WhenTheExitGoes(bool savedOn)
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn, platform: VpnPlatformProfile.Apple);
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var connect = await Record.ExceptionAsync(() => rig.Transport.ConnectAsync("192.0.2.80", 443, CancellationToken.None));

        // Assert
        Assert.Empty(rig.TunnelStarts);
        Assert.IsType<IOException>(connect);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task WithNoProfileLeftToFetch_TheDefaultStaysBlockedAndSaysWhy()
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false);
        rig.Service.ForgetProfile();
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Empty(rig.TunnelStarts);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.NotEqual("VPN is off.", rig.Sut.Status);
    }

    [Fact]
    public async Task TurningUseVpnOff_AfterTheDefaultWasHeld_GoesDirect()
    {
        // Arrange
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false, platform: VpnPlatformProfile.Apple);
        rig.Service.TurnOff();
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Null(rig.Transport.CurrentDialer);
    }
}
