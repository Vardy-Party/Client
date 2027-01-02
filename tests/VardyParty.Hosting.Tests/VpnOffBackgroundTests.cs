using System.Threading.Tasks;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;
using Rig = VardyParty.Hosting.Tests.VpnCoordinatorScenarioTests.Rig;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#583: with VPN off there is nothing to pause when the app leaves the screen.</summary>
public sealed class VpnOffBackgroundTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task LeavingTheApp_WithVpnOff_InstallsNoRoute()
    {
        // Arrange
        using var rig = new Rig(_fixture);

        // Act
        await rig.Sut.SetForegroundAsync(false);

        // Assert
        Assert.Null(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task LeavingTheApp_WithVpnOff_NeverSaysVpnIsOn()
    {
        // Arrange: the viewer turned VPN off.
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.Sut.SetEnabledAsync(false);

        // Act
        await rig.Sut.SetForegroundAsync(false);
        await rig.Sut.SetForegroundAsync(true);

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("VPN is off.", rig.Sut.Status);
    }
}
