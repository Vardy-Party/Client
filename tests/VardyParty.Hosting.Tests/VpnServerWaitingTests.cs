using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#457: a recommended server that is held back says so, and why.</summary>
public sealed class VpnServerWaitingTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly InMemoryVpnUsePreferencesStore _preferences = new();
    private readonly InMemoryVpnProfileStore _profiles = new();
    private readonly ViewingActivity _activity = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _switches = [];
    private string _running = Conf();
    private Func<bool> _switch = () => true;

    [Fact]
    public async Task WhileSomethingPlays_ItSaysSo_AndStopsSayingItOnceMoved()
    {
        // Arrange
        var sut = Sut(ThereName);
        var changes = 0;
        sut.Changed += () => changes++;
        var viewing = await _activity.BeginViewingAsync();
        await sut.CheckAsync();
        var whilePlaying = sut.Waiting;

        // Act
        viewing.Dispose();
        await sut.CheckAsync();

        // Assert
        Assert.Equal(
            "Recommended VPN server " + ThereName + " \u00b7 Southtown, Testland is not in use yet: "
            + "something is playing or a search is running.",
            whilePlaying);
        Assert.Null(sut.Waiting);
        Assert.Equal([Moved], _switches);
        Assert.Equal(2, changes);
    }

    [Theory]
    [InlineData(1, false, "other devices are using this VPN.")]
    [InlineData(0, true, "the local service is using this VPN.")]
    public async Task WhileTheExitIsInUse_ItSaysByWhom(int clients, bool localService, string reason)
    {
        // Arrange
        var sut = Sut(ThereName);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.ExitClientCount).Returns(clients);
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(localService);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.EndsWith(reason, sut.Waiting, StringComparison.Ordinal);
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task AServerThatDidNotTake_SaysItWillBeTriedAgain()
    {
        // Arrange — the running profile stays the same, as after a failed switch.
        var sut = Sut(ThereName);
        await sut.CheckAsync();

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.EndsWith("it did not work just now and will be tried again later.", sut.Waiting, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)] // none is set
    [InlineData(HereName)] // already on it
    public async Task WithNothingToMoveTo_NothingIsWaiting(string? server)
    {
        // Arrange
        var sut = Sut(server);
        using var viewing = await _activity.BeginViewingAsync();

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Waiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandPick_OrNoTunnelOfItsOwn_ClearsWhatWasWaiting(bool handPicked)
    {
        // Arrange
        var sut = Sut(ThereName);
        using var viewing = await _activity.BeginViewingAsync();
        await sut.CheckAsync();
        if (handPicked)
        {
            _preferences.SaveServerPickedByHand(true);
        }
        else
        {
            _running = null!;
        }

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Null(sut.Waiting);
    }

    [Fact]
    public async Task AMoveThatDidNotGoAhead_SaysWhyItIsStillWaiting()
    {
        // Arrange — a local-service starts using the exit as the switch is asked for.
        var sut = Sut(ThereName);
        _switch = () =>
        {
            _fixture.GetMock<IVpnServerSwitch>().SetupGet(t => t.LocalServiceUsingExit).Returns(true);
            return false;
        };

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.EndsWith("the local service is using this VPN.", sut.Waiting, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMoveThatCouldNotBeMade_SaysItWillBeTriedAgain()
    {
        // Arrange — the claim cannot be read; nobody else is using the exit.
        var sut = Sut(ThereName);
        _switch = () => false;

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.EndsWith("it could not be changed just now and will be tried again.", sut.Waiting, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHeldMove_HappensAtTheNextRecheck_WhenNothingAnnouncesTheExitIsFree()
    {
        // Arrange
        var sut = Sut(ThereName);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(true);
        sut.Start();
        await Wait(() => sut.Waiting is not null);
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(false);

        // Act — only time passes: no Changed, no BecameIdle.
        await Wait(() =>
        {
            _time.Advance(VpnServerFollower.HeldRecheck);
            return _switches.Count == 1;
        });
        sut.Dispose();

        // Assert
        Assert.Equal([Moved], _switches);
        Assert.Null(sut.Waiting);
    }

    private static async Task Wait(Func<bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!until())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(20);
        }
    }

    private VpnServerFollower Sut(string? recommended)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(BestVpnServerApi.HttpName))
            .Returns(() => new HttpClient(new Recommending(recommended)) { BaseAddress = new Uri("https://api.example.test/") });
        var api = new BestVpnServerApi(factory.Object, NullLogger<BestVpnServerApi>.Instance);
        var relays = _fixture.GetMock<IVpnRelayList>();
        relays.Setup(r => r.GetRelaysAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Relays);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.OwnTunnelProfile).Returns(() => _running);
        tunnel.SetupGet(t => t.ExitClientCount).Returns(0);
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(false);
        tunnel.Setup(t => t.SwitchServerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string moved, Func<bool> _, CancellationToken _) =>
            {
                _switches.Add(moved);
                return Task.FromResult(_switch());
            });
        return new VpnServerFollower(
            api, relays.Object, tunnel.Object, _profiles, _preferences, _activity,
            NullLogger<VpnServerFollower>.Instance, time: _time);
    }

    /// <summary>The API's answer over HTTP: the named server, or 404 when none is set.</summary>
    private sealed class Recommending(string? server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(server is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{ "server": "{{server}}" }""") });
    }
}
