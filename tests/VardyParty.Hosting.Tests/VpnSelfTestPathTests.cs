using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#485: whose path a hop failure that local-service reports is about.</summary>
public sealed class VpnSelfTestPathTests
{
    [Theory]
    [InlineData("vpn.enabled")]
    [InlineData("exit.ready")]
    [InlineData("tunnel.connected")]
    [InlineData("proxy.open")]
    [InlineData("egress.probe")]
    public void ADeviceThatIsNotOnAnExit_IsNotInLocalServicesPath(string hop)
    {
        // Arrange — no role: a server move has reset the exit and local-service has not taken it back yet.
        var role = VpnRole.None;

        // Act
        var itsPath = VpnCoordinator.SelfTestFailureIsThisDevicesPath(role, attachedToLocalService: false, hop);

        // Assert
        Assert.False(itsPath);
    }

    [Theory]
    [InlineData("vpn.enabled")]
    [InlineData("exit.ready")]
    public void ADeviceOnAnotherDevicesExit_IsInLocalServicesPath(string hop)
    {
        // Arrange
        var role = VpnRole.Watcher;

        // Act
        var itsPath = VpnCoordinator.SelfTestFailureIsThisDevicesPath(role, attachedToLocalService: false, hop);

        // Assert
        Assert.True(itsPath);
    }

    [Theory]
    [InlineData("vpn.enabled", false)]
    [InlineData("exit.ready", false)]
    [InlineData("proxy.open", true)]
    [InlineData("egress.probe", true)]
    public void TheAttachedExit_OwnsOnlyTheHopsThroughItsTunnel(string hop, bool expected)
    {
        // Arrange
        var role = VpnRole.Owner;

        // Act
        var itsPath = VpnCoordinator.SelfTestFailureIsThisDevicesPath(role, attachedToLocalService: true, hop);

        // Assert
        Assert.Equal(expected, itsPath);
    }

    [Theory]
    [InlineData("vpn.enabled")]
    [InlineData("proxy.open")]
    [InlineData("egress.probe")]
    public void AnExitThatIsNotAttached_IsNotInLocalServicesPath(string hop)
    {
        // Arrange — this device runs its own tunnel with no local-service in front of it.
        var role = VpnRole.Owner;

        // Act
        var itsPath = VpnCoordinator.SelfTestFailureIsThisDevicesPath(role, attachedToLocalService: false, hop);

        // Assert
        Assert.False(itsPath);
    }
}
