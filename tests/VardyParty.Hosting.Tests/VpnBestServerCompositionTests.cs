using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#424: the pieces the best-server feature stands on are wired, and safe to tear down.</summary>
public sealed class VpnBestServerCompositionTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheAppContainer_GivesTheFollowerATunnel_AndMarksEveryFindAsViewing()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        using var provider = services.BuildServiceProvider();

        // Act
        var follower = (VpnServerFollower)provider.GetRequiredService<IVpnServerChoice>();
        var orchestrator = provider.GetRequiredService<IStreamResolutionOrchestrator>();

        // Assert
        Assert.True(follower.FollowsATunnel);
        Assert.IsType<ViewingAwareStreamResolutionOrchestrator>(orchestrator);
    }

    [Fact]
    public async Task TheAppContainer_GivesTheCoordinatorTheStartChooser_WhichResolvesWithoutACycle()
    {
        // Arrange — a profile picked up by no list: the pick ends without a server, after resolving its parts.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        services.AddVardyPartyHttpClients();
        var list = _fixture.GetMock<IVpnRelayList>();
        services.AddSingleton(list.Object);
        using var provider = services.BuildServiceProvider();
        var coordinator = (VpnCoordinator)provider.GetRequiredService<IVpnCoordinator>();

        // Act
        var pick = await coordinator.StartServer!.PickAsync(VpnServerFixtures.Conf(), CancellationToken.None);

        // Assert
        Assert.IsType<VpnStartServer>(coordinator.StartServer);
        Assert.Null(pick);
        list.Verify(l => l.GetRelaysAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void DisposingTheContainer_AfterAllThreeDescriberRegistrationsResolved_DoesNotThrow()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        services.AddVardyPartyHttpClients();
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<VpnExitDescriber>();
        provider.GetRequiredService<IVpnExitDescriber>();
        provider.GetRequiredService<IVpnRelayList>();

        // Act
        var failure = Record.Exception(provider.Dispose);

        // Assert
        Assert.Null(failure);
    }

    [Fact]
    public async Task ARelayTheCarrierOpenedForLocalService_CountsAsFetching_ForAShortWhile()
    {
        // Arrange
        using var listener = new HttpListener();
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        listener.Prefixes.Add($"http://127.0.0.1:{port}/vpn/tunnel/");
        listener.Start();
        var accepted = Task.Run(async () => (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket);
        var time = new FakeTimeProvider();
        var exit = _fixture.GetMock<IVpnDialer>();
        exit.Setup(d => d.DialAsync("good.example", 443, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream());
        var sut = new VpnTunnelCarrier { Clock = time };
        await sut.StartAsync(
            new VpnCarrierRequest(new Uri($"ws://127.0.0.1:{port}/vpn/tunnel/"), "", "conn-1", "127.0.0.1", port, "", LocalExit: exit.Object),
            CancellationToken.None);
        var service = await accepted.WaitAsync(TimeSpan.FromSeconds(10));
        var idleAtFirst = sut.RelayedRecently;

        // Act
        await service.SendAsync(
            Encoding.UTF8.GetBytes("""{ "t": "open", "id": 1, "host": "good.example", "port": 443 }"""),
            WebSocketMessageType.Text, true, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.ReceiveAsync(new byte[4096], deadline.Token);
        var afterOpen = sut.RelayedRecently;
        time.Advance(ExitPeerTracker.Window + TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(idleAtFirst);
        Assert.True(afterOpen);
        Assert.False(sut.RelayedRecently);
        await sut.StopAsync();
    }

    [Fact]
    public void ACallerOnThisDevicesOwnAddress_IsActivityNotAnotherDevice_ForAShortWhile()
    {
        // Arrange
        var now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var sut = new ExitPeerTracker(() => now, _ => true);
        sut.Opened("192.0.2.10");
        var whileOpen = sut.OwnAddressActive;
        sut.Closed("192.0.2.10");
        now += ExitPeerTracker.Window;
        var justClosed = sut.OwnAddressActive;

        // Act
        now += TimeSpan.FromSeconds(1);

        // Assert
        Assert.True(whileOpen);
        Assert.True(justClosed);
        Assert.False(sut.OwnAddressActive);
        Assert.Equal(0, sut.Count);
    }
}
