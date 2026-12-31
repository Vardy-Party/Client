using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(Moved, rig.TunnelStarts[1]);
        Assert.Equal(Moved, rig.Service.StoredConf);
        Assert.Equal(Moved, await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.Enabled);
    }

    [Fact]
    public async Task AServerThatCarriesNoTraffic_IsRolledBack_WithItsSavedProfile_AndNotTriedAgain()
    {
        // Arrange — the tunnel starts on the new server, but nothing gets through it.
        var rig = await ConnectedRig();
        rig.Carries = conf => conf != Moved;
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);

        // Act
        await follower.CheckAsync();
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        await follower.CheckAsync();

        // Assert
        Assert.Equal([VpnServerFixtures.Conf(), Moved, VpnServerFixtures.Conf()], rig.TunnelStarts);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.Equal(VpnServerFixtures.Conf(), rig.Service.StoredConf);
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(VpnProfileSupply.ServerCarriedNothingStatus, rig.Sut.Status);
    }

    [Fact]
    public async Task UntilTheNewRouteIsProven_AFindWaits()
    {
        // Arrange
        var rig = await ConnectedRig();
        var proven = false;
        rig.Carries = conf => conf != Moved || proven;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(20);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        var move = follower.CheckAsync();
        await Until(() => rig.TunnelStarts.Count == 2);
        var find = _activity.BeginSearchingAsync();
        var startedWhileUnproven = find.IsCompleted;

        // Act
        proven = true;
        await move;
        using var viewing = await find;

        // Assert
        Assert.False(startedWhileUnproven);
        Assert.Equal(Moved, await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnAppClosedBeforeTheNewRouteIsProven_RestartsOnThePreviousProfile()
    {
        // Arrange
        var rig = await ConnectedRig();
        rig.Carries = conf => conf != Moved;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        using var closing = new CancellationTokenSource();
        var move = follower.CheckAsync(closing.Token);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await closing.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
        var saved = await rig.Profiles.LoadAsync(CancellationToken.None);
        var restarted = NewRig();
        await restarted.Profiles.SaveAsync(saved!);

        // Act
        await restarted.Sut.SetEnabledAsync(true);

        // Assert
        Assert.Equal(VpnServerFixtures.Conf(), saved);
        Assert.Equal([VpnServerFixtures.Conf()], restarted.TunnelStarts);
    }

    [Fact]
    public async Task UseVpnTurnedOffWhileTheNewRouteIsUnproven_StaysOff_WithThePreviousProfile()
    {
        // Arrange
        var rig = await ConnectedRig();
        rig.Carries = conf => conf != Moved;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        var move = rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);

        // Act
        await rig.Sut.SetEnabledAsync(false);
        await move;

        // Assert
        Assert.False(rig.Sut.WantsVpn);
        Assert.Equal(2, rig.TunnelStarts.Count);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AProfileSuppliedWhileTheNewRouteIsUnproven_IsKept()
    {
        // Arrange
        var rig = await ConnectedRig();
        var picked = VpnServerFixtures.Conf(VpnServerFixtures.Key(9), "192.0.2.99:51820");
        rig.Carries = conf => conf != Moved;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        var move = rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);

        // Act
        await rig.Sut.SupplyProfileAsync(picked);
        await move;

        // Assert
        Assert.Equal(picked, rig.TunnelStarts[^1]);
        Assert.Equal(picked, await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithNoSavedChoice_AMoveThatIsRolledBack_NeverGoesDirect(bool previousAnswersAgain)
    {
        // Arrange — the unsaved default turned Use VPN on: the service holds a profile and nobody has chosen.
        var time = new FakeTimeProvider();
        var rig = NewRig(time);
        NobodyElseUsesTheExit();
        rig.Service.HoldProfile(VpnServerFixtures.Conf());
        await rig.Profiles.SaveAsync(VpnServerFixtures.Conf());
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        await rig.Sut.RefreshAsync();
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        // The new server carries nothing; the previous one answers again, or stays slow to.
        rig.Carries = conf => previousAnswersAgain && conf != Moved;
        var move = rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await rig.Sut.RefreshAsync(); // a poll while the new server is unproven
        await Until(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return move.IsCompleted;
        });
        await move;
        if (previousAnswersAgain)
        {
            await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        }

        // Act — a poll after the unsaved default's grace would have run out.
        time.Advance(VpnCoordinator.StageMonitorBudget);
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(!previousAnswersAgain, rig.Sut.State.HeldThroughMove); // verified traffic ends the hold
        Assert.True(rig.Sut.WantsVpn);
        Assert.True(rig.Transport.IsActive);
        Assert.DoesNotContain(null, routes);
        Assert.Equal(VpnServerFixtures.Conf(), rig.TunnelStarts[^1]);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task WithNoSavedChoice_AMoveWhoseTunnelsWillNotStart_StaysOnAndRetriesThePreviousServer()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = NewRig(time);
        NobodyElseUsesTheExit();
        rig.Service.HoldProfile(VpnServerFixtures.Conf());
        await rig.Profiles.SaveAsync(VpnServerFixtures.Conf());
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        await rig.Sut.RefreshAsync();
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = _ => throw new InvalidOperationException("tunnel failed to start");
        await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);
        rig.OnTunnelStart = null;

        // Act — polls after the unsaved default's grace and the retry pause have run out.
        for (var poll = 0; poll < 3; poll++)
        {
            time.Advance(VpnCoordinator.StageMonitorBudget + VpnCoordinator.AutoStartRetry);
            await rig.Sut.RefreshAsync();
        }

        // Assert
        Assert.True(rig.Sut.WantsVpn);
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Transport.IsActive);
        Assert.Equal(VpnServerFixtures.Conf(), rig.TunnelStarts[^1]);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APickTheServiceRefuses_WhileTheNewServerIsUnproven_DoesNotChangeWhatIsKept(bool carries)
    {
        // Arrange
        var rig = await ConnectedRig();
        var proven = false;
        rig.Carries = conf => conf != Moved || proven;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(carries ? 60 : 3);
        var failRestartOnce = !carries;
        var move = rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        rig.Service.Unreachable = true;
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf(VpnServerFixtures.Key(9), "192.0.2.99:51820"));
        rig.Service.Unreachable = false;
        rig.OnTunnelStart = conf =>
        {
            if (failRestartOnce && conf == VpnServerFixtures.Conf())
            {
                failRestartOnce = false;
                throw new InvalidOperationException("tunnel failed to start");
            }
        };

        // Act
        proven = carries;
        await move;

        // Assert
        var kept = carries ? Moved : VpnServerFixtures.Conf();
        Assert.Equal(kept, await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.Equal(kept, rig.TunnelStarts[^1]);
    }

    [Fact]
    public async Task AServerSwitchWhoseTunnelWillNotStart_RestoresThePreviousProfile_NeverDirect()
    {
        // Arrange
        var rig = await ConnectedRig();
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.OnTunnelStart = conf =>
        {
            if (conf == Moved)
                throw new InvalidOperationException("tunnel failed to start");
        };

        // Act
        var attempted = await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);

        // Assert
        Assert.True(attempted);
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(VpnServerFixtures.Conf(), rig.TunnelStarts[^1]);
        Assert.Equal(VpnServerFixtures.Conf(), await rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.StartsWith("The VPN server was not changed:", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerSwitchWhoseAttachFails_NeverGoesDirect_AndKeepsOnlyAProvenServer(bool carries)
    {
        // Arrange
        var rig = await ConnectedRig();
        rig.Carries = conf => conf != Moved || carries;
        var routes = new List<IVpnDialer?>();
        rig.Transport.Changed += () => routes.Add(rig.Transport.CurrentDialer);
        rig.Service.RefuseReady = true;

        // Act
        var tried = await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);

        // Assert
        // Client#444: the tunnel stops, so the new server is not tried and the proven one stays.
        Assert.False(tried);
        var kept = VpnServerFixtures.Conf();
        Assert.DoesNotContain(null, routes);
        Assert.True(rig.Sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal(kept, await rig.Profiles.LoadAsync(CancellationToken.None));
    }

    private readonly ViewingActivity _activity = new();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhileALocalServiceFetchesThroughThisExit_TheExitIsNotRestarted(bool carrierRelaying, bool ownAddress)
    {
        // Arrange — a Find on the same machine: no other device is counted.
        var rig = await ConnectedRig();
        _fixture.GetMock<IVpnCarrierHost>().SetupGet(c => c.RelayedRecently).Returns(carrierRelaying);
        _fixture.GetMock<IVpnExitHost>().SetupGet(e => e.OwnAddressActive).Returns(ownAddress);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);

        // Act
        await follower.CheckAsync();

        // Assert
        Assert.Equal(0, rig.Sut.ExitClientCount);
        Assert.Single(rig.TunnelStarts);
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
        NobodyElseUsesTheExit();
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(1);
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);
        return rig;
    }

    private void NobodyElseUsesTheExit()
    {
        _fixture.GetMock<IVpnCarrierHost>().SetupGet(c => c.IsConnected).Returns(true);
        _fixture.GetMock<IVpnExitHost>().SetupGet(e => e.PeerCount).Returns(0);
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
            _activity,
            NullLogger<VpnServerFollower>.Instance);
    }

    private sealed class Fixed(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
