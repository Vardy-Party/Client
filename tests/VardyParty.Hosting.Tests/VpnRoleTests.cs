using System;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using Rig = VardyParty.Hosting.Tests.VpnCoordinatorScenarioTests.Rig;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The role and route rules of Client#199: business rules on the real coordinator and client route, then an
/// end-to-end check that the app's registration hands the coordinator the route its connections use.
/// </summary>
public sealed class VpnRoleTests
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ADeviceThatSuppliesTheExit_IsTheOwner_AndTurningVpnOffForgetsIt()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var before = rig.Sut.State.Role;

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        var (role, routed) = (rig.Sut.State.Role, rig.Transport.IsActive);
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Equal(VpnRole.None, before);
        Assert.Equal(VpnRole.Owner, role);
        Assert.True(routed);
        Assert.Equal(VpnRole.None, rig.Sut.State.Role);
        Assert.False(rig.Transport.IsActive);
    }

    [Fact]
    public async Task ADeviceThatAdoptedAnotherExit_StaysAWatcherAndNeverGoesDirect_WhenLocalServiceDisappears()
    {
        // Arrange
        var service = new VpnCoordinatorScenarioTests.FakeLocalService
        {
            Current = new VpnSnapshot(
                true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, _fixture.Create<string>(),
                ExitCertSha256: Pin)
        };
        using var rig = new Rig(_fixture, canSupply: false, service: service);
        await rig.Sut.SetEnabledAsync(true);
        var adopted = (rig.Sut.State.Role, rig.Sut.UsesRemoteExit);

        // Act
        service.Down = true;
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal((VpnRole.Watcher, true), adopted);
        Assert.Equal(VpnRole.Watcher, rig.Sut.State.Role);
        Assert.True(rig.Transport.IsActive);
    }

    [Fact]
    public void TheCoordinator_CannotBeBuiltWithoutAClientRoute()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>().Object;
        var exit = _fixture.GetMock<IVpnExitHost>().Object;
        var carrier = _fixture.GetMock<IVpnCarrierHost>().Object;
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>().Object;

        // Act
        var act = () => new VpnCoordinator(
            directory, exit, carrier, tunnel, null!, ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Assert
        Assert.Throws<ArgumentNullException>(act);
    }

    [Fact]
    public void TheAppRegistration_GivesTheCoordinatorTheRouteThatConnectionsDialThrough()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVardyPartyHttpClients();
        using var provider = services.BuildServiceProvider();

        // Act
        var route = provider.GetRequiredService<IVpnClientRoute>();
        var transport = provider.GetRequiredService<IVpnClientTransport>();

        // Assert
        Assert.Same(transport, route);
    }
}
