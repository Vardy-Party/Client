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
/// The exit says why it could not open a host on <c>open-failed</c> (local-service#49):
/// <c>dns</c>, <c>refused</c>, <c>timeout</c> or <c>no-route</c>, and nothing when it does not know.
/// </summary>
public sealed class VpnOpenFailureReasonTests
{
    private const string Host = "pages.example";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData("dns")]
    [InlineData("refused")]
    [InlineData("timeout")]
    [InlineData("no-route")]
    public void ResponseHeader_WithAnAcceptedReason_IsRead(string reason)
    {
        // Arrange
        var header = $"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nx-vardy-open-failed: {reason}\r\n\r\n";

        // Act
        var read = VpnOpenFailure.FromResponseHeader(header);

        // Assert
        Assert.Equal(reason, read);
    }

    [Theory]
    [InlineData("HTTP/1.1 502 Bad Gateway\r\n\r\n")]
    [InlineData("HTTP/1.1 502 Bad Gateway\r\nX-Vardy-Open-Failed: lookup pages.example: no such host\r\n\r\n")]
    [InlineData("HTTP/1.1 502 Bad Gateway\r\nX-Vardy-Open-Failed: DNS\r\n\r\n")]
    public void ResponseHeader_WithoutAnAcceptedReason_GivesNone(string header)
    {
        // Arrange
        var response = header;

        // Act
        var read = VpnOpenFailure.FromResponseHeader(response);

        // Assert
        Assert.Null(read);
    }

    [Fact]
    public void SocketError_ReachingTheProxy_IsNotReportedAsTheHostRefusing()
    {
        // Arrange
        var error = new SocketException((int)SocketError.ConnectionRefused);

        // Act
        var reason = VpnOpenFailure.From(error, timedOut: false);

        // Assert
        Assert.Null(reason);
    }

    [Fact(Timeout = 30000)]
    public async Task WhenTheTunnelNamesAReason_LocalServiceIsToldIt()
    {
        // Arrange
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(Host, 443, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VpnTunnelRefusedException(_fixture.Create<string>(), "dns"));

        // Act
        var answer = await OpenThroughCarrierAsync(dialer.Object);

        // Assert
        Assert.Equal("open-failed", answer.GetProperty("t").GetString());
        Assert.Equal("dns", answer.GetProperty("reason").GetString());
    }

    [Fact(Timeout = 30000)]
    public async Task WhenTheReasonIsNotKnown_NoReasonIsSent()
    {
        // Arrange
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(Host, 443, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));

        // Act
        var answer = await OpenThroughCarrierAsync(dialer.Object);

        // Assert
        Assert.Equal("open-failed", answer.GetProperty("t").GetString());
        Assert.False(answer.TryGetProperty("reason", out _));
    }

    [Fact(Timeout = 45000)]
    public async Task WhenTheOpenRunsOutOfTime_LocalServiceIsToldTimeout()
    {
        // Arrange
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(Host, 443, It.IsAny<CancellationToken>()))
            .Returns<string, int, CancellationToken>(async (_, _, token) =>
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
                return Stream.Null;
            });

        // Act
        var answer = await OpenThroughCarrierAsync(dialer.Object);

        // Assert
        Assert.Equal("timeout", answer.GetProperty("reason").GetString());
    }

    /// <summary>
    /// The adopting device's whole path: carrier, the exit device's TLS proxy, the CONNECT to the
    /// tunnel program (a stand-in answering as the patched one does) and back to LocalService.
    /// </summary>
    [Theory(Timeout = 30000)]
    [InlineData("refused")]
    [InlineData("no-route")]
    [InlineData(null)]
    public async Task ReasonFromTheExitDevicesTunnel_ReachesLocalService(string? reason)
    {
        // Arrange
        using var tunnelProgram = new TcpListener(IPAddress.Loopback, 0);
        tunnelProgram.Start();
        var named = reason is null ? "" : $"X-Vardy-Open-Failed: {reason}\r\n";
        _ = AnswerEveryConnectAsync(tunnelProgram, $"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n{named}\r\n");
        var bearer = _fixture.Create<string>();
        await using var exit = VpnExitProxy.Start(
            IPAddress.Loopback, 0, bearer, new WireProxyDialer(((IPEndPoint)tunnelProgram.LocalEndpoint).Port));

        // Act
        var answer = await OpenThroughCarrierAsync(
            localExit: null, exit.LocalEndpoint.Port, bearer, exit.CertSha256);

        // Assert
        Assert.Equal("open-failed", answer.GetProperty("t").GetString());
        Assert.Equal(reason, answer.TryGetProperty("reason", out var sent) ? sent.GetString() : null);
    }

    private static async Task AnswerEveryConnectAsync(TcpListener listener, string response)
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                await HttpConnectTunnel.ReadStatusLineAndDrainHeadersAsync(stream, CancellationToken.None);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            // The test has finished with the listener.
        }
    }

    /// <summary>Sends one <c>open</c> as LocalService and returns the carrier's answer.</summary>
    private async Task<JsonElement> OpenThroughCarrierAsync(
        IVpnDialer? localExit,
        int exitPort = 9,
        string bearer = "",
        string exitCertSha256 = "")
    {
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
                bearer,
                "conn-1",
                "127.0.0.1",
                exitPort,
                "",
                ExitCertSha256: exitCertSha256,
                LocalExit: localExit),
            CancellationToken.None);
        var serverSocket = await serverSocketTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var open = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id = 7, host = Host, port = 443 }));
        await serverSocket.SendAsync(open, WebSocketMessageType.Text, true, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var buffer = new byte[4096];
        while (true)
        {
            var res = await serverSocket.ReceiveAsync(buffer, deadline.Token);
            if (res.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, res.Count));
            if (doc.RootElement.GetProperty("t").GetString() is "opened" or "open-failed")
            {
                var answer = doc.RootElement.Clone();
                await carrier.StopAsync();
                return answer;
            }
        }
    }
}
