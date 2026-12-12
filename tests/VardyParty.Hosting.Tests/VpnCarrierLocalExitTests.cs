using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using Moq;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// When this device is the exit, the carrier dials the tunnel itself instead of opening a TLS
/// session to its own LAN listener for every relayed connection (TV, 12 Dec 2026: that cost
/// two handshakes and a token check per connection, hundreds of times a minute).
/// </summary>
public sealed class VpnCarrierLocalExitTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact(Timeout = 30000)]
    public async Task Carrier_DialsTheLocalExitDirectly_AndNeverTouchesItsOwnListener()
    {
        // Arrange
        using var ownListener = new TcpListener(IPAddress.Loopback, 0);
        ownListener.Start();
        var listenPort = ((IPEndPoint)ownListener.LocalEndpoint).Port;
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync("pages.example", 443, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryStream());

        int wsPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            wsPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var wsListener = new HttpListener();
        wsListener.Prefixes.Add($"http://127.0.0.1:{wsPort}/vpn/tunnel/");
        wsListener.Start();
        var serverSocketTcs = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var ctx = await wsListener.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            serverSocketTcs.TrySetResult(wsCtx.WebSocket);
        });

        var carrier = new VpnTunnelCarrier();
        await carrier.StartAsync(
            new VpnCarrierRequest(
                new Uri($"ws://127.0.0.1:{wsPort}/vpn/tunnel/"),
                "",
                "conn-1",
                "127.0.0.1",
                listenPort,
                "",
                LocalExit: dialer.Object),
            CancellationToken.None);
        var serverSocket = await serverSocketTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var open = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id = 7, host = "pages.example", port = 443 }));
        await serverSocket.SendAsync(open, WebSocketMessageType.Text, true, CancellationToken.None);
        var answer = "";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        while (answer is not ("opened" or "open-failed"))
        {
            var res = await serverSocket.ReceiveAsync(buffer, deadline.Token);
            if (res.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, res.Count));
            answer = doc.RootElement.GetProperty("t").GetString()!;
        }

        await carrier.StopAsync();

        // Assert
        Assert.Equal("opened", answer);
        dialer.Verify(d => d.DialAsync("pages.example", 443, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(ownListener.Pending());
    }
}
