using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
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
        using var describer = Describer(rig);
        await describer.EnsureFreshAsync();
        var before = describer.Current?.ExitLabel;

        // Act
        await rig.Sut.SwitchServerAsync(VpnServerFixtures.Conf(), Moved, () => true);

        // Assert — nothing asks again: the move itself is what says the name changed.
        Assert.Equal(HereName + " \u00b7 Northtown, Testland", before);
        await Until(() => describer.Current?.ExitLabel == ThereName + " \u00b7 Southtown, Testland");
    }

    [Fact]
    public async Task AHeldBackMove_IsSaid_AndHappensWhenPlaybackEnds()
    {
        // Arrange
        var rig = await ConnectedRig();
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        var viewing = await _activity.BeginViewingAsync();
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
                throw new InvalidOperationException(WireProxyHost.DidNotBecomeReady);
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
        rig.OnTunnelStart = _ => throw new InvalidOperationException(WireProxyHost.DidNotBecomeReady);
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
        rig.OnTunnelStart = _ => throw new InvalidOperationException(WireProxyHost.DidNotBecomeReady);
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.False(rig.Sut.StartFailed);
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

    private VpnExitDescriber Describer(Rig rig)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(new Fixed(HttpStatusCode.OK, RelayListJsonWithPlaces)));
        return new VpnExitDescriber(factory.Object, rig.Sut, rig.Profiles, NullLogger<VpnExitDescriber>.Instance);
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
