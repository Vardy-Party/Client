using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AutoFixture;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#457 end to end: the real coordinator, follower and exit describer.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AfterAServerMove_TheExitIsNamedAsTheNewServer()
    {
        // Arrange — the menu and video info have already read the old server's name.
        var rig = await ConnectedRig();
        var logger = _fixture.GetMock<ILogger<VpnExitDescriber>>();
        using var describer = Describer(rig, logger.Object);
        await describer.EnsureFreshAsync();
        var before = describer.Current?.ExitLabel;

        // Act
        await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);

        // Assert — nothing asks again: the move itself is what says the name changed.
        Assert.Equal(HereName + " \u00b7 Northtown, Testland", before);
        await Until(() => describer.Current?.ExitLabel == ThereName + " \u00b7 Southtown, Testland");
        await Until(() => logger.Invocations.Any(i =>
            i.Arguments[2].ToString()!.StartsWith("VPN exit: ", StringComparison.Ordinal)
            && i.Arguments[2].ToString()!.Contains(ThereName, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AHeldBackMove_IsSaid_AndHappensWhenPlaybackEnds()
    {
        // Arrange
        var rig = await ConnectedRig();
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        var viewing = await _activity.BeginPlayingAsync();
        follower.Start();
        await Until(() => follower.Waiting is not null);
        var startsWhilePlaying = rig.TunnelStarts.Count;

        // Act
        viewing.Dispose();

        // Assert
        await Until(() => rig.TunnelStarts.Count == 2 && follower.Waiting is null);
        Assert.Equal(1, startsWhilePlaying);
    }

    [Fact]
    public async Task ADefaultStartThatIsSlowOnce_IsRetriedAtOnce_AndTheVpnIsOn()
    {
        // Arrange — no saved choice, and the program misses its first readiness wait.
        var rig = await DefaultStartRig();
        var tries = 0;
        rig.OnTunnelStart = _ =>
        {
            if (++tries == 1)
                throw new TunnelNotReadyException();
        };

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(2, tries);
        Assert.True(rig.Sut.WantsVpn);
        Assert.False(rig.Sut.StartFailed);
    }

    [Fact]
    public async Task ADefaultStartThatFails_SaysTheVpnIsOff_UntilARetryWorks()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var rig = await DefaultStartRig(time);
        rig.OnTunnelStart = _ => throw new TunnelNotReadyException();
        await rig.Sut.RefreshAsync();
        var failed = (rig.Sut.StartFailed, rig.Sut.WantsVpn, rig.Sut.Status);

        // Act
        rig.OnTunnelStart = null;
        time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal((true, false, "VPN is off: it could not start. Trying again shortly."), failed);
        Assert.False(rig.Sut.StartFailed);
        Assert.True(rig.Sut.WantsVpn);
    }

    [Fact]
    public async Task TurningUseVpnOffAfterAFailedDefaultStart_StopsSayingItFailed()
    {
        // Arrange
        var rig = await DefaultStartRig();
        rig.OnTunnelStart = _ => throw new TunnelNotReadyException();
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.False(rig.Sut.StartFailed);
    }

    [Fact]
    public async Task APollInsideTheRetryPause_StillSaysWhyTheVpnIsOff()
    {
        // Arrange
        var rig = await FailedDefaultStart(new FakeTimeProvider());

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.StartFailed);
        Assert.Equal(VpnCoordinator.DefaultStartFailedStatus, rig.Sut.Status);
    }

    [Theory]
    [InlineData("no profile")]
    [InlineData("local service gone")]
    [InlineData("another device's claim")]
    public async Task WhenNothingWillBeTriedAgain_ItStopsSayingSo(string what)
    {
        // Arrange
        var rig = await FailedDefaultStart(new FakeTimeProvider());
        var changes = 0;
        rig.Sut.Changed += () => changes++;
        if (what == "no profile")
            rig.Service.HoldProfile(null!);
        else if (what == "local service gone")
            rig.Service.Unreachable = true;
        else
            rig.Service.ClaimByAnotherDevice("Other Eel");

        // Act
        await Record.ExceptionAsync(() => rig.Sut.RefreshAsync());

        // Assert
        Assert.False(rig.Sut.StartFailed);
        Assert.NotEqual(VpnCoordinator.DefaultStartFailedStatus, rig.Sut.Status);
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task ARetryThatFindsTheExitInUse_NoLongerSaysItCouldNotStart()
    {
        // Arrange — another device claims the exit while the retry is starting.
        var time = new FakeTimeProvider();
        var rig = await FailedDefaultStart(time);
        rig.OnTunnelStart = _ => rig.Service.RunByAnotherDevice("Other Eel", "192.0.2.50", 4000);
        time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.StartFailed);
    }

    [Fact]
    public async Task VpnTurnedOffBeforeTheNewRouteIsJudged_DoesNotCountAgainstTheServer()
    {
        // Arrange
        var rig = await ConnectedRig();
        rig.Carries = conf => conf != Moved;
        rig.Sut.ServerProofBudget = TimeSpan.FromSeconds(60);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        var move = follower.CheckAsync();
        await Until(() => rig.TunnelStarts.Count == 2 && rig.Service.ExitReady);
        await rig.Sut.SetEnabledAsync(false);
        await move;
        rig.Carries = _ => true;
        await rig.Sut.SetEnabledAsync(true);
        await Until(() => rig.Sut.ConnectionState == VpnConnectionState.Connected);

        // Act
        await follower.CheckAsync();

        // Assert
        Assert.Null(follower.Waiting);
        Assert.Equal(Moved, rig.TunnelStarts[^1]);
    }

    private async Task<Rig> FailedDefaultStart(TimeProvider time)
    {
        var rig = await DefaultStartRig(time);
        rig.OnTunnelStart = _ => throw new TunnelNotReadyException();
        await rig.Sut.RefreshAsync();
        Assert.True(rig.Sut.StartFailed);
        rig.OnTunnelStart = null;
        return rig;
    }

    private async Task<Rig> DefaultStartRig(TimeProvider? time = null)
    {
        var rig = NewRig(time);
        NobodyElseUsesTheExit();
        rig.Service.HoldProfile(VpnServerFixtures.Conf());
        await rig.Profiles.SaveAsync(VpnServerFixtures.Conf());
        rig.Carries = _ => true;
        rig.Sut.RouteProbeBackoff = TimeSpan.Zero;
        return rig;
    }

    private VpnExitDescriber Describer(Rig rig, ILogger<VpnExitDescriber> logger)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJsonWithPlaces)));
        return new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, logger);
    }

    private static string RelayListJsonWithPlaces => System.Text.Json.JsonSerializer.Serialize(new
    {
        locations = new System.Collections.Generic.Dictionary<string, object>
        {
            ["zz-aaa"] = new { city = Here.City, country = Here.Country },
            ["zz-bbb"] = new { city = There.City, country = There.Country },
        },
        wireguard = new
        {
            relays = new[]
            {
                new { hostname = HereName, location = "zz-aaa", public_key = HereKey, ipv4_addr_in = HereAddress, active = true },
                new { hostname = ThereName, location = "zz-bbb", public_key = ThereKey, ipv4_addr_in = ThereAddress, active = true },
            },
        },
    });
}
