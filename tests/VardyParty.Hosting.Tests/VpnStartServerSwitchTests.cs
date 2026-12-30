using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#457 end to end: a fresh app, the API's answer and the provider list over HTTP, the real
/// coordinator and a local-service. The tunnel connects once. Shares the rig of the profile switch.
/// </summary>
public sealed partial class VpnProfileSwitchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task AtStart_TheTunnelConnectsOnce_ToTheRecommendedServer(bool? savedChoice)
    {
        // Arrange
        var app = await NewStart(savedChoice);
        var routes = new List<IVpnDialer?>();
        app.Rig.Transport.Changed += () => routes.Add(app.Rig.Transport.CurrentDialer);

        // Act
        await app.Rig.Sut.RefreshAsync();
        await Until(() => app.Rig.Sut.ConnectionState == VpnConnectionState.Connected && _activity.IsIdle);
        using var follower = app.Follower();
        await follower.CheckAsync();

        // Assert
        Assert.Equal([Moved], app.Rig.TunnelStarts);
        Assert.Equal(Moved, await app.Rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.DoesNotContain(null, routes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task AtStart_ARecommendedServerThatCarriesNothing_GivesWayToTheSavedOne_AndIsNotTriedAgain(
        bool? savedChoice)
    {
        // Arrange
        var app = await NewStart(savedChoice);
        app.Rig.Carries = conf => conf != Moved;
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(1);

        // Act
        await app.Rig.Sut.RefreshAsync();
        await Until(() => app.Rig.TunnelStarts.Count == 2 && _activity.IsIdle
            && app.Rig.Sut.ConnectionState == VpnConnectionState.Connected);
        using var follower = app.Follower();
        await follower.CheckAsync();

        // Assert
        Assert.Equal(VpnServerFixtures.Conf(), app.Rig.Service.StoredConf);
        Assert.Equal(VpnServerFixtures.Conf(), app.Rig.TunnelStarts[1]);
        Assert.Equal(VpnServerFixtures.Conf(), await app.Rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.Equal(2, app.Rig.TunnelStarts.Count);
        Assert.False(app.Rig.Sut.State.HeldThroughMove);
    }

    [Fact]
    public async Task AtStart_WhenTheRecommendationDoesNotComeInTime_TheSavedServerIsUsed()
    {
        // Arrange
        var app = await NewStart(savedChoice: true, apiAnswers: false);

        // Act
        var start = app.Rig.Sut.RefreshAsync();
        await Until(() =>
        {
            app.ChooserTime.Advance(TimeSpan.FromSeconds(1));
            return start.IsCompleted;
        });
        await start;

        // Assert
        Assert.Equal([VpnServerFixtures.Conf()], app.Rig.TunnelStarts);
    }

    [Fact]
    public async Task AtStart_AProfilePickedByHand_IsTheOneStarted()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        app.Preferences.SaveServerPickedByHand(true);

        // Act
        await app.Rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal([VpnServerFixtures.Conf()], app.Rig.TunnelStarts);
    }

    [Fact]
    public async Task AtStart_ATunnelThatDoesNotStart_KeepsTheSavedProfile_AndTheRetryUsesTheRecommendation()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var app = await NewStart(savedChoice: true, time: time);
        app.Rig.OnTunnelStart = _ => throw new InvalidOperationException("tunnel failed to start");
        await app.Rig.Sut.RefreshAsync();
        var keptAfterFailure = await app.Rig.Profiles.LoadAsync(CancellationToken.None);
        app.Rig.OnTunnelStart = null;

        // Act
        time.Advance(VpnCoordinator.AutoStartRetry);
        await app.Rig.Sut.RefreshAsync();
        await Until(() => _activity.IsIdle);

        // Assert
        Assert.Equal(VpnServerFixtures.Conf(), keptAfterFailure);
        Assert.Equal([Moved], app.Rig.TunnelStarts);
    }

    [Fact]
    public async Task AtStart_UseVpnTurnedOffBeforeTheNewRouteIsProven_KeepsTheSavedProfile()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        app.Rig.Carries = conf => conf != Moved;
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        await app.Rig.Sut.RefreshAsync();

        // Act
        await app.Rig.Sut.SetEnabledAsync(false);
        await Until(() => _activity.IsIdle);

        // Assert
        Assert.Single(app.Rig.TunnelStarts);
        Assert.Equal(VpnServerFixtures.Conf(), await app.Rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AfterAStartOnTheRecommendedServer_DiagnosticsNameThatServer()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        await app.Rig.Sut.RefreshAsync();
        await Until(() => app.Rig.Sut.ConnectionState == VpnConnectionState.Connected && _activity.IsIdle);

        // Act
        await app.Rig.Sut.RunDiagnosticsAsync();
        await Until(() => app.Rig.Sut.Status.StartsWith(VpnSelfTestStatus.ForPrefix, StringComparison.Ordinal));

        // Assert
        Assert.Contains("Good Possum (" + ThereName + ")", app.Rig.Sut.Status, StringComparison.Ordinal);
    }

    private sealed record Start(
        Rig Rig,
        InMemoryVpnUsePreferencesStore Preferences,
        FakeTimeProvider ChooserTime,
        Func<VpnServerFollower> Follower);

    /// <summary>A fresh process: a saved profile, one the service holds, nothing running.</summary>
    private async Task<Start> NewStart(bool? savedChoice, bool apiAnswers = true, TimeProvider? time = null)
    {
        NobodyElseUsesTheExit();
        var preferences = new InMemoryVpnUsePreferencesStore();
        if (savedChoice is { } on)
        {
            preferences.SaveUseVpn(on);
        }

        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJson)));
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(apiAnswers
                ? new Fixed(HttpStatusCode.OK, $$"""{ "server": "{{ThereName}}" }""")
                : new Silent())
            {
                BaseAddress = new Uri("https://api.example.test/"),
            });
        var api = new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance);
        var chooserTime = new FakeTimeProvider();
        var tries = new VpnServerMemory();
        VpnExitDescriber? relays = null;
        var chooser = new VpnStartServer(
            api,
            () => relays!,
            preferences,
            _activity,
            tries,
            new ChangeVersions(),
            NullLogger<VpnStartServer>.Instance,
            time: chooserTime);
        var rig = NewRig(time, chooser, preferences);
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        rig.Service.HoldProfile(VpnServerFixtures.Conf());
        await rig.Profiles.SaveAsync(VpnServerFixtures.Conf());
        relays = new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
        return new Start(rig, preferences, chooserTime, () => new VpnServerFollower(
            api, relays, rig.Sut, rig.Profiles, preferences, _activity,
            NullLogger<VpnServerFollower>.Instance, time: chooserTime, tries: tries));
    }

    /// <summary>A server that never answers; ends only when the request is abandoned.</summary>
    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
