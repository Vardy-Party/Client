using System;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#489 end to end: the real coordinator and directory against a local-service over HTTP that answers its
/// self-test from its own state ("vpn is off"). Why this device's VPN did not start stays on the status line.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    private const string StartFailure = "tunnel failed to start";

    [Fact]
    public async Task TurningUseVpnOn_WhenTheTunnelWillNotStart_KeepsTheReason_ThroughAPoll()
    {
        // Arrange
        var rig = NewRig();
        rig.Service.SelfTestReportsState = true;
        await rig.Profiles.SaveAsync(RelayConf("192.0.2.71"));
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);

        // Act
        await rig.Sut.SetEnabledAsync(true);
        var afterTheStart = rig.Sut.Status;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(StartFailure, afterTheStart);
        Assert.Equal(StartFailure, rig.Sut.Status);
        Assert.Equal(0, rig.Service.SelfTests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNeitherProfileStarts_TheStatusKeepsSayingWhy(bool standalone)
    {
        // Arrange
        var rig = NewRig();
        rig.Service.Unreachable = standalone;
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.71"));
        rig.Service.SelfTestReportsState = true;
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);

        // Act
        await rig.Sut.SupplyProfileAsync(RelayConf("192.0.2.72"));

        // Assert
        Assert.Contains(StartFailure, rig.Sut.Status, StringComparison.Ordinal);
        Assert.Contains("did not restart", rig.Sut.Status, StringComparison.Ordinal);
        Assert.Equal(0, rig.Service.SelfTests);
    }

    [Fact]
    public async Task ASavedOnRetry_ThatCannotStartTheTunnelEither_KeepsTheReason()
    {
        // Arrange — local-service holds the household's profile, so the next poll tries the start again.
        var rig = NewRig();
        rig.Service.HoldProfile(RelayConf("192.0.2.71"));
        rig.Service.SelfTestReportsState = true;
        await rig.Profiles.SaveAsync(RelayConf("192.0.2.71"));
        rig.OnTunnelStart = _ => throw new InvalidOperationException(StartFailure);
        await rig.Sut.SetEnabledAsync(true);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(StartFailure, rig.Sut.Status);
        Assert.Equal(0, rig.Service.SelfTests);
    }
}
