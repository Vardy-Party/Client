using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VardyParty.Hosting;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The exit device's carrier (TV/Android or Windows) relays LocalService's page, probe and
/// segment connections into the exit. Rules: every open gets an answer (opened or
/// open-failed, never silence), and each host's opened/failed counts and the exit's own
/// refusal reach the device log (liveverse "tunnel connection failed", 6 Dec 2026).
/// </summary>
public class VpnCarrierRelayCountsTests
{
    [Fact(Timeout = 30000)]
    [Trait("Protocol", "CLI-RLY-02")]
    public async Task Carrier_CountsOpensPerHost_AndLogsTheExitsRefusalForAFailedHost()
    {
        // Arrange: a fake exit (HTTP CONNECT) that refuses one host, and a fake LocalService websocket.
        using var exit = new TcpListener(IPAddress.Loopback, 0);
        exit.Start();
        var exitPort = ((IPEndPoint)exit.LocalEndpoint).Port;
        using var stopExit = new CancellationTokenSource();
        var exitLoop = RunFakeExitAsync(exit, refuseHost: "liveverse.example", stopExit.Token);

        using var wsListener = new HttpListener();
        int wsPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            wsPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        wsListener.Prefixes.Add($"http://127.0.0.1:{wsPort}/vpn/tunnel/");
        wsListener.Start();
        var serverSocketTcs = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var ctx = await wsListener.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            serverSocketTcs.TrySetResult(wsCtx.WebSocket);
        });

        var logger = new ListLogger();
        var carrier = new VpnTunnelCarrier(logger);
        await carrier.StartAsync(
            new VpnCarrierRequest(
                new Uri($"ws://127.0.0.1:{wsPort}/vpn/tunnel/"),
                "",
                "conn-1",
                "127.0.0.1",
                exitPort,
                ""),
            CancellationToken.None);
        var serverSocket = await serverSocketTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act: two pages on a good host (one on a non-standard port), one on the refused host.
        var opens = new[] { (1, "good.example", 443), (2, "good.example", 8443), (3, "liveverse.example", 443) };
        foreach (var (id, host, port) in opens)
        {
            var open = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "open", id, host, port }));
            await serverSocket.SendAsync(open, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        var answers = new Dictionary<int, string>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        while (answers.Count < 3)
        {
            var res = await serverSocket.ReceiveAsync(buffer, deadline.Token);
            if (res.MessageType != WebSocketMessageType.Text)
                continue;
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, res.Count));
            var kind = doc.RootElement.GetProperty("t").GetString()!;
            if (kind is "opened" or "open-failed")
                answers[doc.RootElement.GetProperty("id").GetInt32()] = kind;
        }

        await carrier.StopAsync();
        stopExit.Cancel();

        // Assert
        Assert.Equal("opened", answers[1]);
        Assert.Equal("opened", answers[2]);
        Assert.Equal("open-failed", answers[3]);
        Assert.Equal(2, carrier.RelayStats.For("good.example")!.Opened);
        Assert.Equal(1, carrier.RelayStats.For("liveverse.example")!.Failed);
        var failure = Assert.Single(logger.Lines, l => l.Contains("liveverse.example:443 failed through the exit", StringComparison.Ordinal));
        // A refusal is retried once inside the open timeout before answering open-failed (21:08, statics2).
        Assert.Contains(logger.Lines, l => l.Contains("liveverse.example:443 attempt 1 failed", StringComparison.Ordinal));
        Assert.Contains("502", failure, StringComparison.Ordinal);
        Assert.Contains("opened 0 failed 1", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Lines, l => l.Contains("mullvad", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RelayHostStats_SummaryListsBusiestHostsFirst()
    {
        // Arrange
        var stats = new VpnRelayHostStats();
        stats.Record("a.example", opened: true);
        stats.Record("b.example", opened: true);
        stats.Record("b.example", opened: false);
        stats.Record("b.example", opened: true);

        // Act
        var summary = stats.Summary();

        // Assert
        Assert.Equal(4, stats.Total);
        Assert.StartsWith("b.example opened 2 failed 1", summary, StringComparison.Ordinal);
        Assert.Contains("a.example opened 1 failed 0", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void RelayHostStats_Describe_NeverNamesTheProvider()
    {
        var text = VpnRelayHostStats.Describe(new System.IO.IOException("Mullvad relay refused"));
        Assert.DoesNotContain("mullvad", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VPN relay refused", text, StringComparison.Ordinal);
    }

    private static async Task RunFakeExitAsync(TcpListener exit, string refuseHost, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await exit.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var header = new StringBuilder();
                    var one = new byte[1];
                    while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (await stream.ReadAsync(one, cancellationToken) == 0)
                            return;
                        header.Append((char)one[0]);
                    }

                    var refused = header.ToString().StartsWith("CONNECT " + refuseHost + ":", StringComparison.Ordinal);
                    var reply = refused ? "HTTP/1.1 502 Bad Gateway\r\n\r\n" : "HTTP/1.1 200 Connection established\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancellationToken);
                    if (!refused)
                    {
                        try
                        {
                            await Task.Delay(Timeout.Infinite, cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                }
            }, CancellationToken.None);
        }
    }

    private sealed class ListLogger : ILogger<VpnTunnelCarrier>
    {
        private readonly List<string> _lines = new();

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                    return _lines.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
                _lines.Add(formatter(state, exception));
        }
    }
}
