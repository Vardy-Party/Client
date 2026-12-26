using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Auth;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Catalog;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>The presence socket follows the first-party route: over the VPN once it is verified (Client#378).</summary>
public sealed class PresenceVpnRouteTests : IAsyncDisposable
{
    private const string Match = "harbour league|northbridge rovers|eastvale athletic";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly FakePresenceServer _server = new();
    private readonly Mock<IVpnCoordinator> _coordinator;
    private readonly Mock<IVpnClientTransport> _transport;
    private readonly PresenceSession _session;
    private readonly PresenceSocketClient _socket;
    private readonly PresenceRuntime _sut;
    private readonly HttpMessageInvoker _invoker;
    private readonly List<bool> _connects = [];
    private VpnConnectionState _state = VpnConnectionState.Off;

    public PresenceVpnRouteTests()
    {
        _coordinator = _fixture.GetMock<IVpnCoordinator>();
        _coordinator.SetupGet(c => c.ConnectionState).Returns(() => _state);
        _transport = _fixture.GetMock<IVpnClientTransport>();
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync("pip-token");

        // The real routing policy; each path notes that it carried a connect.
        _invoker = new HttpMessageInvoker(new FirstPartyApiRoutingHandler(
            new Path(this, viaVpn: true),
            new Path(this, viaVpn: false),
            () => _state == VpnConnectionState.Connected));
        var sharing = new StreamHealthDataCollectionPreference(
            new InMemoryStreamHealthDataCollectionPreferencesStore());
        sharing.SetEnabled(true);
        _session = new PresenceSession(sharing);
        _socket = new PresenceSocketClient(
            _session,
            tokens.Object,
            (uri, token, ct) => PresenceServiceCollectionExtensions.ConnectAsync(_invoker, uri, token, ct),
            PresenceSocketClient.SocketUri(_server.BaseUrl, Guid.NewGuid()),
            _fixture.Create<ILogger<PresenceSocketClient>>());
        _sut = new PresenceRuntime(
            _session,
            _socket,
            _fixture.Create<INativeVideoPlayerService>(),
            new SelectionState(),
            _fixture.Create<ILogger<PresenceRuntime>>(),
            _transport.Object,
            _coordinator.Object);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _socket.DisposeAsync();
        await _server.DisposeAsync();
        _invoker.Dispose();
        _session.Dispose();
    }

    private void Vpn(VpnConnectionState state)
    {
        _state = state;
        _coordinator.Raise(c => c.Changed += null);
    }

    private bool[] Connects()
    {
        lock (_connects)
        {
            return [.. _connects];
        }
    }

    private async Task StartWatching()
    {
        _sut.Start();
        _session.SetSignedIn(true);
        _session.PlayerShown(Match);
        _session.PictureConfirmed();
        await Until(() => Watches() == 1);
    }

    private int Watches() =>
        System.Linq.Enumerable.Count(_server.Received, m => m == "pip-token:" + PresenceProtocol.Watch(Match));

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the socket");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ARouteVerifiedAfterTheDialerWasInstalled_MovesTheSocketOntoTheVpn()
    {
        // Arrange
        _state = VpnConnectionState.Reconnecting;
        await StartWatching();
        _transport.Raise(t => t.Changed += null);
        await Until(() => Watches() == 2);

        // Act
        Vpn(VpnConnectionState.Connected);
        await Until(() => Watches() == 3);

        // Assert
        Assert.Equal([false, false, true], Connects());
    }

    [Fact]
    public async Task ARouteThatIsLost_MovesTheSocketBackToDirect()
    {
        // Arrange
        _state = VpnConnectionState.Connected;
        await StartWatching();

        // Act
        Vpn(VpnConnectionState.Reconnecting);
        await Until(() => Watches() == 2);

        // Assert
        Assert.Equal([true, false], Connects());
    }

    [Fact]
    public async Task OtherVpnNews_LeavesTheSocketAlone()
    {
        // Arrange
        _state = VpnConnectionState.Connected;
        await StartWatching();

        // Act
        Vpn(VpnConnectionState.Connected);
        await Task.Delay(500);

        // Assert
        Assert.Equal([true], Connects());
    }

    private sealed class Path(PresenceVpnRouteTests test, bool viaVpn) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (test._connects)
            {
                test._connects.Add(viaVpn);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
