using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#424 end to end: the API's answer over HTTP, the provider list over HTTP, the real
/// coordinator and a local-service that holds the claim. Shares the rig of the profile switch.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task TheRecommendedServer_IsAppliedToTheRunningExit_NeverDirect()
    {
        // Arrange
        var rig = await ConnectedRig();
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);

        // Act
        follower.Start();
        await Until(() => rig.TunnelStarts.Count == 2);
        await Until(() => rig.Service.ExitReady);

        // Assert
        Assert.Equal(Moved, rig.TunnelStarts[1]);
        Assert.Equal(Moved, rig.Service.StoredConf);
        Assert.Equal(Moved, await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.Enabled);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "zz-ccc-wg-009")]
    public async Task AMissingEndpointOrUnknownServer_ChangesNothing(HttpStatusCode status, string server)
    {
        // Arrange
        var rig = await ConnectedRig();
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        using var follower = Follower(rig, status, server);

        // Act
        await follower.CheckAsync();

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.Equal(1, rig.Service.Stores);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.Empty(routes);
    }

    [Fact]
    public async Task AServerSwitch_AfterUseVpnWasTurnedOff_DoesNotTurnItBackOn()
    {
        // Arrange
        var rig = await ConnectedRig();
        await rig.Sut.SetEnabledAsync(false);

        // Act
        await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);

        // Assert
        Assert.Single(rig.TunnelStarts);
        Assert.False(rig.Sut.WantsVpn);
        Assert.False(rig.Transport.IsActive);
    }

    private async Task<Rig> ConnectedRig()
    {
        var rig = NewRig();
        _fixture.GetMock<IVpnCarrierHost>().SetupGet(c => c.IsConnected).Returns(true);
        _fixture.GetMock<IVpnExitHost>().SetupGet(e => e.PeerCount).Returns(0);
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        rig.Sut.MarkRouteVerified();
        return rig;
    }

    private VpnServerFollower Follower(Rig rig, HttpStatusCode status, string server)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJson)));
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(new Fixed(status, $$"""{ "server": "{{server}}", "measuredAt": "2030-01-02T03:04:05Z" }"""))
            {
                BaseAddress = new Uri("https://api.example.test/"),
            });
        return new VpnServerFollower(
            new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance),
            new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance),
            rig.Sut,
            rig.Profiles,
            new InMemoryVpnUsePreferencesStore(),
            new ViewingActivity(),
            NullLogger<VpnServerFollower>.Instance);
    }

    private sealed class Fixed(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
