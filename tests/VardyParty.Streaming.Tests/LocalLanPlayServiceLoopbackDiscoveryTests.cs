using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.LocalService.Abstractions;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// A LocalService on the same machine but in another network namespace (WSL2 mirrored
/// networking: Windows service, Linux client) never sees the limited broadcast, yet answers a
/// loopback probe. Discovery must fall back to loopback once the broadcast round is silent.
/// </summary>
[Collection("UdpDiscoveryPorts")]
public class LocalLanPlayServiceLoopbackDiscoveryTests
{
    // Last discovery port: the dev-machine service normally owns the first one.
    private static readonly int Port = DiscoveryProtocol.DiscoveryPorts[^1];

    [Fact]
    public async Task LoopbackProbe_ReachesSameMachineService()
    {
        // Arrange
        using var responder = BindResponder();
        if (responder is null)
        {
            return; // port taken on this machine; nothing to assert against
        }

        var probesSeen = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var echo = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var received = await responder.ReceiveAsync(cts.Token);
                if (!Encoding.UTF8.GetString(received.Buffer).Contains(DiscoveryProtocol.ProbeType, StringComparison.Ordinal))
                {
                    continue;
                }

                Interlocked.Increment(ref probesSeen);
                var reply = Encoding.UTF8.GetBytes(
                    $"{{\"type\":\"{DiscoveryProtocol.ResponseType}\",\"httpPort\":5019,\"version\":1}}");
                await responder.SendAsync(reply, reply.Length, received.RemoteEndPoint);
            }
        }, cts.Token);

        var sut = new LocalLanPlayService(
            new HttpClient(new OkHandler()),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);

        // Act
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        var probe = Encoding.UTF8.GetBytes(
            $"{{\"type\":\"{DiscoveryProtocol.ProbeType}\",\"version\":{DiscoveryProtocol.Version}}}");
        var url = await sut.DiscoverViaLoopbackAsync(client, probe, new[] { Port }, cts.Token);
        cts.Cancel();
        await Task.WhenAny(echo);

        // Assert
        Assert.True(probesSeen > 0, "the loopback probe never reached the responder");
        if (url is not null)
        {
            Assert.Contains("127.0.0.1", url, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DiscoverViaLoopback_NothingListening_ReturnsNull()
    {
        // Arrange
        var sut = new LocalLanPlayService(
            new HttpClient(new OkHandler()),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        // Act
        var url = await sut.DiscoverViaLoopbackAsync(client, new byte[] { 1 }, new[] { 9 }, CancellationToken.None);

        // Assert
        Assert.Null(url);
    }

    private static UdpClient? BindResponder()
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, Port));
            return udp;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
    }
}
