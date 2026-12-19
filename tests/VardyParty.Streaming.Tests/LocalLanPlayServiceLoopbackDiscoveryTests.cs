using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// A LocalService on the same machine but in another network namespace (WSL2 mirrored
/// networking: Windows service, Linux client) never sees the limited broadcast, yet answers a
/// loopback probe. Discovery falls back to loopback ONLY once the broadcast round is silent, so
/// hosts where broadcast works keep their LAN endpoint. Every test talks to a real UDP socket
/// bound to an ephemeral loopback port, so none depends on a fixed port being free.
/// </summary>
public class LocalLanPlayServiceLoopbackDiscoveryTests
{
    private const string HttpsReply =
        "{\"type\":\"" + DiscoveryProtocol.ResponseType + "\",\"httpPort\":5019,\"httpsPort\":5020,\"version\":1}";

    private const string HttpOnlyReply =
        "{\"type\":\"" + DiscoveryProtocol.ResponseType + "\",\"httpPort\":5019,\"version\":1}";

    [Fact]
    public async Task DiscoverViaLoopback_HttpsAnnouncement_ReturnsTheLoopbackEndpoint()
    {
        // Arrange
        using var responder = new ScriptedResponder(answerFrom: 1, HttpsReply);
        var sut = CreateSut();
        using var client = NewClient();

        // Act
        var url = await sut.DiscoverViaLoopbackAsync(client, Probe(), new[] { responder.Port }, CancellationToken.None);

        // Assert
        Assert.Equal("https://127.0.0.1:5020", url);
        Assert.Equal(1, responder.DatagramsSeen);
    }

    [Fact]
    public async Task DiscoverViaLoopback_PlainHttpOnlyAnnouncement_IsIgnored()
    {
        // Arrange
        using var responder = new ScriptedResponder(answerFrom: 1, HttpOnlyReply);
        var sut = CreateSut();
        using var client = NewClient();

        // Act
        var url = await sut.DiscoverViaLoopbackAsync(client, Probe(), new[] { responder.Port }, CancellationToken.None);

        // Assert
        Assert.Null(url);
        Assert.Equal(1, responder.DatagramsSeen);
    }

    [Fact]
    public async Task DiscoverViaLoopback_NothingListening_ReturnsNull()
    {
        // Arrange
        var sut = CreateSut();
        using var client = NewClient();
        var unusedPort = FreeUdpPort();

        // Act
        var url = await sut.DiscoverViaLoopbackAsync(client, Probe(), new[] { unusedPort }, CancellationToken.None);

        // Assert
        Assert.Null(url);
    }

    [Fact]
    public async Task DiscoverViaUdp_BroadcastRoundAnswered_NeverProbesLoopback()
    {
        // Arrange: the "broadcast" destination is the responder itself, answering the first probe.
        using var responder = new ScriptedResponder(answerFrom: 1, HttpsReply);
        var sut = CreateSut(responder.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Act
        var url = await sut.DiscoverViaUdpAsync(cts.Token);
        await Task.Delay(300, CancellationToken.None); // a stray loopback probe would land by now

        // Assert
        Assert.Equal("https://127.0.0.1:5020", url);
        Assert.Equal(1, responder.DatagramsSeen);
    }

    [Fact]
    public async Task DiscoverViaUdp_SilentBroadcastRound_FallsBackToLoopbackAfterTheBroadcastWait()
    {
        // Arrange: the responder ignores the first (broadcast-round) probe and answers the second
        // (loopback-round) one, like a service in another network namespace.
        using var responder = new ScriptedResponder(answerFrom: 2, HttpsReply);
        var sut = CreateSut(responder.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = Stopwatch.StartNew();

        // Act
        var url = await sut.DiscoverViaUdpAsync(cts.Token);
        clock.Stop();

        // Assert
        Assert.Equal("https://127.0.0.1:5020", url);
        Assert.Equal(2, responder.DatagramsSeen);
        Assert.True(clock.ElapsedMilliseconds >= 1000, $"loopback was tried before the broadcast round gave up ({clock.ElapsedMilliseconds} ms)");
    }

    [Fact]
    public async Task DiscoverViaUdp_NobodyAnswers_ReturnsNull()
    {
        // Arrange
        using var responder = new ScriptedResponder(answerFrom: int.MaxValue, HttpsReply);
        var sut = CreateSut(responder.Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Act
        var url = await sut.DiscoverViaUdpAsync(cts.Token);

        // Assert
        Assert.Null(url);
        Assert.Equal(2, responder.DatagramsSeen);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.7", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.50", false)]
    [InlineData("10.0.0.4", false)]
    public void IsSameMachineReply_OnlyLoopbackSenders(string address, bool expected)
    {
        // Arrange
        var remote = IPAddress.Parse(address);

        // Act
        var same = LocalLanPlayService.IsSameMachineReply(remote);

        // Assert
        Assert.Equal(expected, same);
    }

    private static LocalLanPlayService CreateSut(int? discoveryPort = null)
    {
        var sut = new LocalLanPlayService(
            new HttpClient(new OkHandler()),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        if (discoveryPort is { } port)
        {
            sut.DiscoveryBroadcastAddress = IPAddress.Loopback;
            sut.DiscoveryPortsForTests = new[] { port };
        }

        return sut;
    }

    private static UdpClient NewClient()
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        return client;
    }

    private static byte[] Probe() => Encoding.UTF8.GetBytes(
        $"{{\"type\":\"{DiscoveryProtocol.ProbeType}\",\"version\":{DiscoveryProtocol.Version}}}");

    private static int FreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    /// <summary>
    /// A fake LocalService discovery socket on an ephemeral loopback port: counts the probe
    /// datagrams it receives and answers only from the Nth one on.
    /// </summary>
    private sealed class ScriptedResponder : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _seen;

        public ScriptedResponder(int answerFrom, string reply)
        {
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            var payload = Encoding.UTF8.GetBytes(reply);
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    UdpReceiveResult received;
                    try
                    {
                        received = await _udp.ReceiveAsync(_stop.Token);
                    }
                    catch (Exception) when (_stop.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!Encoding.UTF8.GetString(received.Buffer).Contains(DiscoveryProtocol.ProbeType, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var n = Interlocked.Increment(ref _seen);
                    if (n >= answerFrom)
                    {
                        await _udp.SendAsync(payload, payload.Length, received.RemoteEndPoint);
                    }
                }
            });
        }

        public int Port { get; }

        public int DatagramsSeen => Volatile.Read(ref _seen);

        public void Dispose()
        {
            _stop.Cancel();
            _udp.Dispose();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _stop.Dispose();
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
