using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnExitDescriberTests
{
    private const string RelayKey = "MOk2OTDEaFFN4vsCAgf+qQi6IlY99nCeDEzpXyo65wg=";

    private const string RelayListJson = """
        {
          "locations": {
            "fr-mrs": { "country": "France", "city": "Marseille" },
            "gb-lon": { "country": "UK", "city": "London" }
          },
          "wireguard": {
            "relays": [
              { "hostname": "gb-lon-wg-001", "location": "gb-lon", "ipv4_addr_in": "192.0.2.50", "public_key": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" },
              { "hostname": "fr-mrs-wg-001", "location": "fr-mrs", "ipv4_addr_in": "138.199.15.162", "ipv6_addr_in": "2a02:6ea0:dc05::a15f", "public_key": "MOk2OTDEaFFN4vsCAgf+qQi6IlY99nCeDEzpXyo65wg=" }
            ]
          }
        }
        """;

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Conf(string endpoint = "138.199.15.162:51820", string peerKey = RelayKey) => $"""
        [Interface]
        # Device: Good Eel
        PrivateKey = {Convert.ToBase64String(new byte[32])}
        Address = 10.64.0.2/32
        DNS = 100.64.0.0

        [Peer]
        PublicKey = {peerKey}
        AllowedIPs = 0.0.0.0/0,::0/0
        Endpoint = {endpoint}
        """;

    [Fact]
    public async Task ARunningTunnel_IsNamedFromWhatItWasStartedOn_NotTheSavedProfile()
    {
        // Arrange
        var coordinator = _fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.Enabled).Returns(true);
        coordinator.SetupGet(c => c.RemoteProfileInUse).Returns((VpnProfileInUse?)null);
        coordinator.SetupGet(c => c.RunningProfile).Returns(Conf("192.0.2.50:51820", new string('A', 43) + "="));
        _fixture.GetMock<IVpnProfileStore>()
            .Setup(s => s.LoadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Conf());
        using var sut = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object,
            coordinator.Object,
            _fixture.GetMock<IVpnProfileStore>().Object,
            NullLogger<VpnExitDescriber>.Instance);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal("192.0.2.50", sut.Current?.EndpointHost);
    }

    [Fact]
    public async Task ATunnelThatStartsWhileTheSavedProfileIsRead_IsTheOneNamed()
    {
        // Arrange
        string? running = null;
        var coordinator = _fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.Enabled).Returns(true);
        coordinator.SetupGet(c => c.RemoteProfileInUse).Returns((VpnProfileInUse?)null);
        coordinator.SetupGet(c => c.RunningProfile).Returns(() => running);
        _fixture.GetMock<IVpnProfileStore>()
            .Setup(s => s.LoadAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                running = Conf("192.0.2.50:51820", new string('A', 43) + "=");
                return Conf();
            });
        using var sut = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object,
            coordinator.Object,
            _fixture.GetMock<IVpnProfileStore>().Object,
            NullLogger<VpnExitDescriber>.Instance);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal("192.0.2.50", sut.Current?.EndpointHost);
    }

    [Fact]
    public void ConfDiagnostics_ReadTheDeviceNamePeerKeyAndEndpointHost()
    {
        // Arrange
        var conf = Conf();

        // Act
        var device = WireGuardConfDiagnostics.DescribeDeviceName(conf);
        var key = WireGuardConfDiagnostics.DescribePeerPublicKey(conf);
        var host = WireGuardConfDiagnostics.DescribeEndpointHost(conf);
        var v6 = WireGuardConfDiagnostics.DescribeEndpointHost(Conf("[2a02:6ea0:dc05::a15f]:51820"));

        // Assert
        Assert.Equal("Good Eel", device);
        Assert.Equal(RelayKey, key);
        Assert.Equal("138.199.15.162", host);
        Assert.Equal("2a02:6ea0:dc05::a15f", v6);
    }

    [Theory]
    [InlineData(RelayKey, "203.0.113.1")]
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=", "138.199.15.162")]
    [InlineData(null, "2a02:6ea0:dc05::a15f")]
    [InlineData(null, "fr-mrs-wg-001.relays.mullvad.net")]
    public void RelayList_Find_MatchesByKeyThenAddressThenHostname(string? key, string host)
    {
        // Arrange
        using var document = JsonDocument.Parse(RelayListJson);
        var relays = WireGuardRelayList.Parse(document.RootElement);

        // Act
        var relay = WireGuardRelayList.Find(relays, key, host);

        // Assert
        Assert.NotNull(relay);
        Assert.Equal("fr-mrs-wg-001", relay.Hostname);
        Assert.Equal("Marseille", relay.City);
        Assert.Equal("France", relay.Country);
    }

    [Fact]
    public async Task EnsureFresh_WhenVpnIsOn_DescribesTheDeviceRelayAndPlace()
    {
        // Arrange
        var handler = new StubHandler(_ => Json(RelayListJson));
        var (sut, _) = await NewAsync(handler);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        var current = Assert.IsType<VpnExitDescription>(sut.Current);
        Assert.Equal("Good Eel", current.DeviceName);
        Assert.Equal("fr-mrs-wg-001 \u00b7 Marseille, France", current.ExitLabel);
        Assert.Equal(VpnExitDescriber.RelayListUri, handler.LastUri);
    }

    [Fact]
    public async Task EnsureFresh_WhenTheRelayListFails_StillNamesTheDeviceAndTheRelayAddress()
    {
        // Arrange
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var (sut, _) = await NewAsync(handler);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        var current = Assert.IsType<VpnExitDescription>(sut.Current);
        Assert.Equal("Good Eel", current.DeviceName);
        Assert.Equal("138.199.15.162", current.ExitLabel);
    }

    [Fact]
    public async Task EnsureFresh_AfterAFailure_RetriesOnlyAfterTheBackoff()
    {
        // Arrange
        var fail = true;
        var handler = new StubHandler(_ => fail ? throw new HttpRequestException("no route") : Json(RelayListJson));
        var time = new ManualTime();
        var (sut, _) = await NewAsync(handler, time: time);
        await sut.EnsureFreshAsync();
        fail = false;

        // Act
        await sut.EnsureFreshAsync();
        var requestsInsideBackoff = handler.Requests;
        time.Advance(VpnExitDescriber.FailureRetry);
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal(1, requestsInsideBackoff);
        Assert.Equal(2, handler.Requests);
        Assert.Equal("fr-mrs-wg-001 \u00b7 Marseille, France", sut.Current?.ExitLabel);
    }

    [Fact]
    public async Task EnsureFresh_IsCachedForTheTtl()
    {
        // Arrange
        var handler = new StubHandler(_ => Json(RelayListJson));
        var time = new ManualTime();
        var (sut, _) = await NewAsync(handler, time: time);

        // Act
        await sut.EnsureFreshAsync();
        time.Advance(TimeSpan.FromHours(1));
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task WhenVpnIsOff_ReportsNothingAndMakesNoRequest()
    {
        // Arrange
        var handler = new StubHandler(_ => Json(RelayListJson));
        var (sut, _) = await NewAsync(handler, enabled: false, state: VpnConnectionState.Off);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Null(sut.Current);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task CoordinatorChanged_RaisesUpdatedSoThePanelRedraws()
    {
        // Arrange
        var (sut, coordinator) = await NewAsync(new StubHandler(_ => Json(RelayListJson)));
        var raised = 0;
        sut.Updated += () => Interlocked.Increment(ref raised);

        // Act
        coordinator.Raise(c => c.Changed += null);

        // Assert
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task EnsureFresh_WhenOneCallerStopsWaiting_TheSharedFetchStillLandsForTheOthers()
    {
        // Arrange — two overlays ask at once; the first closes mid-fetch.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new GatedHandler(release.Task, RelayListJson);
        var (sut, _) = await NewAsync(handler);
        using var closing = new CancellationTokenSource();
        var first = sut.EnsureFreshAsync(closing.Token);
        var second = sut.EnsureFreshAsync();

        // Act
        closing.Cancel();
        await first;
        release.SetResult();
        await second;

        // Assert — one request, and it succeeded (no failure hold-off armed).
        Assert.Equal(1, handler.Requests);
        Assert.Equal("fr-mrs-wg-001 \u00b7 Marseille, France", sut.Current?.ExitLabel);
    }

    [Fact]
    public async Task Updated_IsRaisedOutsideTheLock()
    {
        // Arrange — a UI handler that reads Current on another thread must not
        // wait on the describer's lock.
        var (sut, _) = await NewAsync(new StubHandler(_ => Json(RelayListJson)));
        var readFromAnotherThread = true;
        sut.Updated += () =>
        {
            var read = Task.Run(() => sut.Current);
            readFromAnotherThread &= read.Wait(TimeSpan.FromSeconds(2));
        };

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.True(readFromAnotherThread);
        Assert.NotNull(sut.Current?.ExitLabel);
    }

    [Fact]
    public async Task EnsureFresh_WhenTheProfileStoreThrows_DoesNotThrow()
    {
        // Arrange — callers fire and forget; nothing may escape.
        var coordinator = _fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.Enabled).Returns(true);
        coordinator.SetupGet(c => c.RunningProfile).Returns((string?)null);
        coordinator.SetupGet(c => c.ConnectionState).Returns(VpnConnectionState.Connected);
        var store = _fixture.GetMock<IVpnProfileStore>();
        store.Setup(s => s.LoadAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("profile is locked"));
        using var sut = new VpnExitDescriber(
            _fixture.GetMock<IHttpClientFactory>().Object,
            coordinator.Object,
            store.Object,
            NullLogger<VpnExitDescriber>.Instance);

        // Act
        var error = await Record.ExceptionAsync(() => sut.EnsureFreshAsync());

        // Assert
        Assert.Null(error);
    }

    [Fact]
    public async Task EnsureFresh_AfterDispose_DoesNothing()
    {
        // Arrange
        var handler = new StubHandler(_ => Json(RelayListJson));
        var (sut, _) = await NewAsync(handler);
        sut.Dispose();

        // Act
        var error = await Record.ExceptionAsync(() => sut.EnsureFreshAsync());

        // Assert
        Assert.Null(error);
        Assert.Equal(0, handler.Requests);
    }

    private static async Task<(VpnExitDescriber Sut, Mock<IVpnCoordinator> Coordinator)> NewAsync(
        HttpMessageHandler handler,
        bool enabled = true,
        VpnConnectionState state = VpnConnectionState.Connected,
        TimeProvider? time = null)
    {
        var fixture = AutoMoqFixture.Create();
        var factory = fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var coordinator = fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.Enabled).Returns(enabled);
        coordinator.SetupGet(c => c.RunningProfile).Returns((string?)null);
        coordinator.SetupGet(c => c.ConnectionState).Returns(state);
        // This device runs its own tunnel (the fixture would otherwise invent another device's profile).
        coordinator.SetupGet(c => c.RemoteProfileInUse).Returns((VpnProfileInUse?)null);
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(Conf());
        var sut = new VpnExitDescriber(
            factory.Object,
            coordinator.Object,
            store,
            NullLogger<VpnExitDescriber>.Instance,
            time);
        return (sut, coordinator);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            LastUri = request.RequestUri;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class GatedHandler(Task gate, string body) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            await gate.WaitAsync(cancellationToken);
            return Json(body);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _utc = new(2026, 12, 5, 22, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utc;

        public void Advance(TimeSpan delta) => _utc += delta;
    }
}
