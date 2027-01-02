using System.Threading;
using System.Threading.Tasks;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#583: leaving the app with VPN off leaves traffic direct.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Theory]
    [InlineData(false, false)] // never chose, local-service holds no profile
    [InlineData(false, true)]
    [InlineData(true, false)] // the viewer turned it off
    [InlineData(true, true)]
    public async Task LeavingTheAppWithVpnOff_AndComingBack_LeavesTrafficDirect(bool turnedOff, bool serviceHoldsAProfile)
    {
        // Arrange
        var rig = NewRig();
        if (serviceHoldsAProfile)
            rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        if (turnedOff)
        {
            await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
            await rig.Sut.SetEnabledAsync(false);
        }

        // Act
        await rig.Sut.SetForegroundAsync(false);
        var away = rig.Transport.CurrentDialer;
        await rig.Sut.SetForegroundAsync(true);
        var returned = rig.Transport.CurrentDialer;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Null(away);
        Assert.Null(returned);
        Assert.Null(rig.Transport.CurrentDialer);
        Assert.False(rig.Sut.Enabled);
        Assert.False(rig.Sut.WantsVpn);
    }
}
