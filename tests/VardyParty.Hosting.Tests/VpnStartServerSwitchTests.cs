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
        await Until(() => app.Rig.Sut.ConnectionState == VpnConnectionState.Connected && !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));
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
        await Until(() => app.Rig.TunnelStarts.Count == 2 && !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching)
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
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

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
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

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
        await Until(() => app.Rig.Sut.ConnectionState == VpnConnectionState.Connected && !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Act
        await app.Rig.Sut.RunDiagnosticsAsync();
        await Until(() => app.Rig.Sut.Status.StartsWith(VpnSelfTestStatus.ForPrefix, StringComparison.Ordinal));

        // Assert
        Assert.Contains("Good Possum (" + ThereName + ")", app.Rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfterAStartOnAServer_AnOlderAnswer_DoesNotMoveIt()
    {
        // Arrange
        var app = await NewStart(savedChoice: true, answerVersions: [7, 6]);
        await app.Rig.Sut.RefreshAsync();
        await Until(() => app.Rig.Sut.ConnectionState == VpnConnectionState.Connected && !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));
        using var follower = app.Follower();

        // Act
        await follower.CheckAsync();

        // Assert
        Assert.Equal([Moved], app.Rig.TunnelStarts);
        Assert.Equal(Moved, await app.Rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AtStart_WhenTheTunnelCannotBeClearedFirst_AFindIsNotLeftWaiting()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        _fixture.GetMock<IVpnCarrierHost>()
            .Setup(c => c.StopAsync())
            .Returns(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching)
                ? Task.CompletedTask
                : Task.FromException(new InvalidOperationException("the carrier did not stop")));

        // Act
        await Record.ExceptionAsync(() => app.Rig.Sut.RefreshAsync());
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Empty(app.Rig.TunnelStarts);
        Assert.Equal(VpnServerFixtures.Conf(), await app.Rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.False(app.Tries.TriedRecently(ThereName, app.ChooserTime.GetUtcNow()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AtStart_WhenTheExitCannotBeAttached_TheSavedProfileIsKept_AndTheServerIsNotTried(bool takenByAnother)
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        app.Rig.Service.RefuseReady = !takenByAnother;
        app.Rig.Service.TakenBy = takenByAnother ? "Red Kite" : null;

        // Act
        await Record.ExceptionAsync(() => app.Rig.Sut.RefreshAsync());
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal([Moved], app.Rig.TunnelStarts);
        Assert.Equal(VpnServerFixtures.Conf(), await app.Rig.Profiles.LoadAsync(CancellationToken.None));
        Assert.False(app.Tries.TriedRecently(ThereName, app.ChooserTime.GetUtcNow()));
    }

    [Fact]
    public async Task AtStart_WithNoLocalService_ThisDeviceConnectsOnce_ToTheRecommendedServer()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        app.Rig.Service.Unreachable = true;

        // Act
        // Two polls in a row, so a service that is only restarting is not raced for the key.
        await Record.ExceptionAsync(() => app.Rig.Sut.RefreshAsync());
        await app.Rig.Sut.RefreshAsync();
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal([Moved], app.Rig.TunnelStarts);
        Assert.Equal(Moved, await app.Rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AtStart_BackgroundedBeforeTheNewRouteIsProven_KeepsTheSavedProfile()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        app.Rig.Carries = conf => conf != Moved;
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        await app.Rig.Sut.RefreshAsync();

        // Act
        await app.Rig.Sut.SetForegroundAsync(false);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(VpnServerFixtures.Conf(), await app.Rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AtStart_AFindStartedBeforeTheNewRouteIsProven_WaitsForIt()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        var carries = false;
        app.Rig.Carries = _ => Volatile.Read(ref carries);
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        await app.Rig.Sut.RefreshAsync();

        // Act
        var find = _activity.BeginSearchingAsync();
        var waited = !find.IsCompleted;
        Volatile.Write(ref carries, true);
        using var viewing = await find.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.True(waited);
        Assert.Equal(Moved, await app.Rig.Profiles.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ADiagnosticsBudgetThatEndsWhileTheServerIsNamed_KeepsTheReport()
    {
        // Arrange
        NobodyElseUsesTheExit();
        var time = new FakeTimeProvider();
        var naming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chooser = _fixture.GetMock<IVpnStartServer>();
        chooser.Setup(c => c.DescribeAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string? _, string? _, CancellationToken token) =>
            {
                naming.TrySetResult();
                return new TaskCompletionSource<string?>().Task.WaitAsync(token);
            });
        var rig = NewRig(time, chooser.Object);
        rig.Carries = _ => true;
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        await rig.Sut.RunDiagnosticsAsync();
        await naming.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // Act
        time.Advance(VpnCoordinator.SelfTestBudget);
        await Until(() => rig.Sut.Status.StartsWith(VpnSelfTestStatus.ForPrefix, StringComparison.Ordinal)
            || rig.Sut.Status == VpnSelfTestStatus.Incomplete);

        // Assert
        Assert.StartsWith(VpnSelfTestStatus.ForPrefix, rig.Sut.Status, StringComparison.Ordinal);
    }

    // ---- business rule (Client#550): while the recommended server is not yet proven, it is the one named ----

    [Fact]
    public async Task BeforeTheRecommendedServerIsProven_TheMenuNamesIt_NotTheSavedOne()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        var carries = false;
        app.Rig.Carries = _ => Volatile.Read(ref carries);
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        await app.Rig.Sut.RefreshAsync();
        using var describer = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object, app.Rig.Sut, app.Rig.Profiles, NullLogger<VpnExitDescriber>.Instance);

        // Act
        await describer.EnsureFreshAsync();
        var named = describer.Current?.RelayHostname;
        var saved = await app.Rig.Profiles.LoadAsync(CancellationToken.None);
        Volatile.Write(ref carries, true);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(ThereName, named);
        Assert.Equal(VpnServerFixtures.Conf(), saved);
    }

    // ---- end to end (Client#550): the menu and the diagnostics line name the same server ----

    [Fact]
    public async Task BeforeTheRecommendedServerIsProven_TheDiagnosticsLineAndTheMenuAgree()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        var carries = false;
        app.Rig.Carries = _ => Volatile.Read(ref carries);
        app.Rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        await app.Rig.Sut.RefreshAsync();
        using var describer = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object, app.Rig.Sut, app.Rig.Profiles, NullLogger<VpnExitDescriber>.Instance);

        // Act
        await app.Rig.Sut.RunDiagnosticsAsync();
        await Until(() => app.Rig.Sut.Status.StartsWith(VpnSelfTestStatus.ForPrefix, StringComparison.Ordinal));
        var line = app.Rig.Sut.Status;
        await describer.EnsureFreshAsync();
        var menu = describer.Current?.RelayHostname;
        Volatile.Write(ref carries, true);
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Contains(ThereName, line, StringComparison.Ordinal);
        Assert.Equal(ThereName, menu);
    }

    // ---- Client#550: the tunnel is up before local-service has attached it ----

    [Fact]
    public async Task WhileTheFirstAttachIsHeld_TheRecommendedServerIsTheRunningProfile_AndTheSavedOneIsNotNamed()
    {
        // Arrange
        var app = await NewStart(savedChoice: true);
        var enable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Rig.Service.EnableGate = enable.Task;
        using var describer = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object, app.Rig.Sut, app.Rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
        var starting = app.Rig.Sut.RefreshAsync();
        await Until(() => app.Rig.Service.EnablesAsked > 0);

        // Act
        await describer.EnsureFreshAsync();
        var named = describer.Current?.RelayHostname;
        var running = app.Rig.Sut.RunningProfile;
        enable.SetResult();
        await starting;
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(Moved, running);
        Assert.NotEqual(HereName, named);
    }

    [Fact]
    public async Task WhileASwitchedProfilesAttachIsHeld_ItIsTheRunningProfile()
    {
        // Arrange
        NobodyElseUsesTheExit();
        var rig = NewRig();
        rig.Carries = _ => true;
        await rig.Sut.SupplyProfileAsync(VpnServerFixtures.Conf());
        var enable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.EnableGate = enable.Task;
        var asked = rig.Service.EnablesAsked;
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJson)));
        using var describer = new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
        var switching = rig.Sut.SupplyProfileAsync(Moved);
        await Until(() => rig.Service.EnablesAsked > asked);

        // Act
        await describer.EnsureFreshAsync();
        var named = describer.Current?.RelayHostname;
        var running = rig.Sut.RunningProfile;
        enable.SetResult();
        await switching;

        // Assert
        Assert.Equal(Moved, running);
        Assert.Equal(ThereName, named);
    }

    [Fact]
    public async Task WhenTheRecommendedServerCannotBeAttached_TheMenuGoesBackToTheSavedOne()
    {
        // Arrange: the menu has read the relay list, so it follows every change of the coordinator.
        var app = await NewStart(savedChoice: true);
        app.Rig.Service.RefuseReady = true;
        using var describer = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object, app.Rig.Sut, app.Rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
        var named = new List<string?>();
        describer.Updated += () => { lock (named) named.Add(describer.Current?.RelayHostname); };

        // Act
        await Record.ExceptionAsync(() => app.Rig.Sut.RefreshAsync());
        await Until(() => !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));
        var running = app.Rig.Sut.RunningProfile;
        await describer.EnsureFreshAsync();

        // Assert
        Assert.Null(running);
        Assert.Equal(HereName, describer.Current?.RelayHostname);
    }

    private sealed record Start(
        Rig Rig,
        InMemoryVpnUsePreferencesStore Preferences,
        FakeTimeProvider ChooserTime,
        Func<VpnServerFollower> Follower,
        VpnServerMemory Tries);

    /// <summary>A fresh process: a saved profile, one the service holds, nothing running.</summary>
    private async Task<Start> NewStart(
        bool? savedChoice, bool apiAnswers = true, TimeProvider? time = null, long[]? answerVersions = null)
    {
        var asked = 0;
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
            .Returns(() => new HttpClient(answerVersions is not null
                ? new Versioned(() => answerVersions[Math.Min(asked++, answerVersions.Length - 1)])
                : apiAnswers
                    ? new Fixed(HttpStatusCode.OK, $$"""{ "server": "{{ThereName}}" }""")
                    : new Silent())
            {
                BaseAddress = new Uri("https://api.example.test/"),
            });
        var api = new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance);
        var chooserTime = new FakeTimeProvider();
        var tries = new VpnServerMemory();
        var versions = new ChangeVersions();
        VpnExitDescriber? relays = null;
        var chooser = new VpnStartServer(
            api,
            () => relays!,
            preferences,
            _activity,
            tries,
            versions,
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
            NullLogger<VpnServerFollower>.Instance, time: chooserTime, versions: versions, tries: tries), tries);
    }

    /// <summary>The API's answer: first the recommended server, later (an older cache) the saved one.</summary>
    private sealed class Versioned(Func<long> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var version = next();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{ "server": "{{(version == 7 ? ThereName : HereName)}}" }"""),
            };
            response.Headers.Add(ChangeVersions.HeaderName, ChangeVersions.VpnBestServer + "=" + version);
            return Task.FromResult(response);
        }
    }

    /// <summary>A server that never answers.</summary>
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
