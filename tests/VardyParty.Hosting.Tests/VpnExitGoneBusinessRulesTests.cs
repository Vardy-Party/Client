using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.TestSupport;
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

    private const string RecommendedRelay = "192.0.2.72";

    /// <summary>A watcher on by default whose first start of its own is moved to a recommended server.</summary>
    private async Task<(Rig Rig, FakeTimeProvider Time, TaskCompletionSource Settled)> RigWithARecommendedServer()
    {
        var time = new FakeTimeProvider();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = _fixture.GetMock<IDisposable>();
        hold.Setup(h => h.Dispose()).Callback(() => settled.TrySetResult());
        var chooser = _fixture.GetMock<IVpnStartServer>();
        chooser.Setup(c => c.PickAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnStartServerPick(RelayConf(RecommendedRelay), hold.Object, () => { }));
        var rig = await RigWithoutAProfileOnAnotherDevicesExit(savedOn: false, time: time, startServer: chooser.Object);
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(2);
        return (rig, time, settled);
    }

    private static async Task SettleAsync(Rig rig, FakeTimeProvider time, TaskCompletionSource settled)
    {
        await Until(() =>
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            return settled.Task.IsCompleted;
        });
    }

    /// <summary>Well past the grace an unsaved default has to verify its own tunnel.</summary>
    private static async Task PollPastTheGrace(Rig rig, FakeTimeProvider time)
    {
        for (var poll = 0; poll < 3; poll++)
        {
            await rig.Sut.RefreshAsync();
            time.Advance(TimeSpan.FromMinutes(1));
        }

        await rig.Sut.RefreshAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnByDefault_WhenTheRecommendedServerCarriesNothing_NeverGoesDirect(bool savedServerCarries)
    {
        // Arrange
        var (rig, time, settled) = await RigWithARecommendedServer();
        rig.Carries = conf => savedServerCarries && conf == RelayConf("192.0.2.71");
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await SettleAsync(rig, time, settled);
        await PollPastTheGrace(rig, time);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.NotNull(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task OnByDefault_WhenTheAttachOnTheRecommendedServerFails_NeverGoesDirect()
    {
        // Arrange
        var (rig, time, settled) = await RigWithARecommendedServer();
        rig.Carries = _ => false;
        rig.Service.RefuseReady = true;
        rig.Service.TurnOff();

        // Act
        await rig.Sut.RefreshAsync();
        await SettleAsync(rig, time, settled);
        rig.Service.RefuseReady = false;
        await PollPastTheGrace(rig, time);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.NotNull(rig.Transport.CurrentDialer);
    }


    [Theory]
    [InlineData("android")]
    [InlineData("android-tv")]
    public async Task AnExitThatPaused_NeverGoesDirectOnReturn_AndTurningUseVpnOffStillDoes(string head)
    {
        // Arrange
        var rig = await RigAsExitOnByDefault(VpnPlatformProfile.FromName(head));
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");
        await rig.Sut.SetForegroundAsync(true);
        await rig.Sut.RefreshAsync();
        var whileHeld = rig.Transport.CurrentDialer;

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.IsType<FailClosedDialer>(whileHeld);
        Assert.Null(rig.Transport.CurrentDialer);
    }


    [Theory]
    [InlineData("android", "stopped")]
    [InlineData("android", "restarting")]
    [InlineData("android-tv", "reproving")]
    public async Task ABlockedExitThatPaused_NeverGoesDirectOnReturn_AndTurningUseVpnOffStillDoes(string head, string reset)
    {
        // Arrange
        var rig = await RigAsExitOnByDefault(VpnPlatformProfile.FromName(head));
        await ResetTheRoute(rig, reset);
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.ClaimByAnotherDevice("Famed Toucan");
        await rig.Sut.SetForegroundAsync(true);
        await rig.Sut.RefreshAsync();
        var whileHeld = rig.Transport.CurrentDialer;

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.IsType<FailClosedDialer>(whileHeld);
        Assert.Null(rig.Transport.CurrentDialer);
    }

}
