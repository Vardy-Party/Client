using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Text;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#454: leaving the app and coming back while the VPN reconnects, through the real games service, the real
/// local-service monitor and the real routing policy with the fail-closed dialer installed.
/// </summary>
public sealed class AppReturnEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<string?> _warnings = new();
    private readonly ConcurrentQueue<string?> _errors = new();
    private int _fetches;
    private int _checks;
    private volatile bool _serviceAnswers;

    [Fact]
    public async Task ReturningWhileTheVpnReconnects_LoadsGamesDirect_AndNeverSaysTheServiceIsUnavailable()
    {
        // Arrange
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.WantsVpn).Returns(true);
        vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Reconnecting);
        vpn.SetupGet(v => v.PhaseStatus).Returns(new VpnPhaseStatus(VpnPhase.VerifyingTraffic));
        using var policy = new HttpClient(new FirstPartyApiRoutingHandler(
            new VpnDialerHandler(),
            new GamesHandler(() => Interlocked.Increment(ref _fetches)),
            vpnRouteUp: () => false));
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .Returns(async () =>
            {
                using var response = await policy.GetAsync("https://api.example.test/new");
                response.EnsureSuccessStatusCode();
                return new Dictionary<string, List<Game>> { ["League Alpha"] = [] };
            });
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var games = new EnrichedGameService(
            api.Object,
            bbc.Object,
            _fixture.GetMock<IGameMatcher>().Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            Options.Create(new GamesApiSettings
            {
                RefreshSchedule = 3600,
                CallTimeoutSeconds = 5,
                M3U8CallTimeoutSeconds = 5,
                MaxRetries = 0
            }),
            NullLogger<EnrichedGameService>.Instance);
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref _checks);
                return Task.FromResult(_serviceAnswers);
            });
        lan.SetupGet(s => s.LastHealthStatus).Returns((HttpStatusCode?)null);
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        using var monitor = new LocalLanServiceAvailabilityMonitor(
            lan.Object,
            NullLogger<LocalLanServiceAvailabilityMonitor>.Instance,
            trust: null,
            vpn.Object,
            new FakeTimeProvider());
        monitor.WarningStream.Subscribe(warning => _warnings.Enqueue(warning));
        games.ErrorStream.Subscribe(error => _errors.Enqueue(error));
        var sut = new AppForegroundRefresh(monitor, games);
        _serviceAnswers = true;
        monitor.Start();
        games.StartBackgroundPolling();
        await Until(() => Volatile.Read(ref _fetches) == 1);

        // Act
        sut.SetForeground(false);
        _serviceAnswers = false;
        var checksBefore = Volatile.Read(ref _checks);
        sut.SetForeground(true);
        await Until(() => Volatile.Read(ref _fetches) == 2);
        await Until(() => Volatile.Read(ref _checks) > checksBefore);
        await Task.Delay(100);

        // Assert (the local-service was checked above, with no time passing)
        Assert.All(_warnings, Assert.Null);
        Assert.All(_errors, Assert.Null);
    }

    [Theory]
    [InlineData(new[] { true }, 0)]
    [InlineData(new[] { false, true }, 1)]
    [InlineData(new[] { false, false, true, true }, 1)]
    [InlineData(new[] { false, true, false, true }, 2)]
    public void BusinessRule_OneRefreshForEachReturnFromTheBackground(bool[] foreground, int refreshes)
    {
        // Arrange
        var games = _fixture.GetMock<IEnrichedGameService>();
        var monitor = _fixture.GetMock<ILocalLanServiceAvailabilityMonitor>();
        var sut = new AppForegroundRefresh(monitor.Object, games.Object);

        // Act
        foreach (var state in foreground)
        {
            sut.SetForeground(state);
        }

        // Assert (the local-service was checked above, with no time passing)
        games.Verify(g => g.RefreshOnReturn(), Times.Exactly(refreshes));
        foreach (var state in foreground)
        {
            monitor.Verify(m => m.SetForeground(state), Times.AtLeastOnce);
        }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }

    private sealed class VpnDialerHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new IOException("VPN tunnel is not connected.");
    }

    private sealed class GamesHandler(Action called) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            called();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }
    }
}
