using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using AutoFixture;
using AutoFixture.AutoMoq;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Hosting;
using VardyParty.TestSupport;

namespace VardyParty.Hosting.Tests;

public sealed class VpnCoordinatorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task SupplyProfile_StoresBeforeEnable_AndDoesNotEchoTheKey()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var order = new List<string>();
        var directory = _fixture.GetMock<IVpnDirectory>();
        directory.SetupGet(d => d.ConnectionId).Returns("client-1");
        directory.SetupGet(d => d.ServiceBaseUrl).Returns("http://192.0.2.10:8756");
        directory.Setup(d => d.StoreAsync(conf, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("store"))
            .ReturnsAsync(Snapshot(enabled: false, token: null));
        directory.Setup(d => d.EnableAsync("192.0.2.20", 48732, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("enable"))
            .ReturnsAsync(Snapshot(enabled: true, token: "tunnel-token"));
        directory.Setup(d => d.AccessTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("access-token");
        var exit = _fixture.GetMock<IVpnExitHost>();
        exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732));
        var carrier = _fixture.GetMock<IVpnCarrierHost>();
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        var sut = new VpnCoordinator(
            directory.Object,
            exit.Object,
            carrier.Object,
            tunnel.Object,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance);

        // Act
        await sut.SupplyProfileAsync(conf);

        // Assert
        Assert.Equal(["store", "enable"], order);
        Assert.True(sut.Enabled);
        Assert.DoesNotContain(secret, sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.MarkReadyAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        exit.Verify(e => e.UseToken("tunnel-token"), Times.Once);
        carrier.Verify(c => c.StartAsync(It.Is<VpnCarrierRequest>(r => r.TunnelToken == "tunnel-token" && r.ListenHost == "192.0.2.20"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupply_DoesNotEnable()
    {
        // Arrange
        var directory = _fixture.GetMock<IVpnDirectory>();
        var sut = new VpnCoordinator(
            directory.Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            new FixedVpnSupplyGate(false),
            NullLogger<VpnCoordinator>.Instance);

        // Act
        await sut.SetEnabledAsync(true);

        // Assert
        Assert.False(sut.Enabled);
        Assert.Contains("cannot supply", sut.Status, StringComparison.Ordinal);
        directory.Verify(d => d.EnableAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void WireProxyConfig_AppendsALoopbackHttpProxy()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\nDNS = 100.64.0.0\n";

        // Act
        var ini = WireProxyConfig.Build(conf, 25345);

        // Assert
        Assert.Contains("BindAddress = 127.0.0.1:25345", ini, StringComparison.Ordinal);
        Assert.Contains("DNS = 100.64.0.0", ini, StringComparison.Ordinal);
        Assert.Contains(secret, ini, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WireProxyHost_WhenTheProgramIsMissing_DoesNotEchoTheProfile()
    {
        // Arrange
        var secret = Convert.ToBase64String(new byte[32]);
        var conf = "[Interface]\nPrivateKey = " + secret + "\n";
        var sut = new WireProxyHost(Path.Combine(Path.GetTempPath(), "missing-wireproxy-" + Guid.NewGuid().ToString("N")));

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.StartAsync(conf, 25345, CancellationToken.None));

        // Assert
        Assert.Equal("The Mullvad tunnel program was not found.", error.Message);
        Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RelayFrames_RoundTripAPayload()
    {
        // Arrange
        var payload = Encoding.UTF8.GetBytes("playlist");

        // Act
        var frame = VpnRelayFrames.EncodeData(7, payload);
        var decoded = VpnRelayFrames.TryDecodeData(frame, out var streamId, out var body);

        // Assert
        Assert.True(decoded);
        Assert.Equal(7, streamId);
        Assert.Equal(payload, body);
    }

    [Fact]
    public async Task ExitProxy_RejectsABadToken_AndRelaysAnAuthorizedConnect()
    {
        // Arrange
        var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var dialer = new OriginDialer(((IPEndPoint)origin.LocalEndpoint).Port);
        await using var proxy = VpnExitProxy.Start(IPAddress.Loopback, 0, "tunnel-token", dialer);
        var endpoint = (IPEndPoint)proxy.LocalEndpoint;

        // Act
        var denied = await ConnectAsync(endpoint, "nope", "cdn.example", 443);
        var allowed = await ConnectAsync(endpoint, "tunnel-token", "cdn.example", 443);
        using var client = allowed.Client;
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /live HTTP/1.1\r\n\r\n"));
        using var accepted = await origin.AcceptTcpClientAsync();
        var buffer = new byte[32];
        var read = await accepted.GetStream().ReadAsync(buffer);

        // Assert
        Assert.StartsWith("HTTP/1.1 407", denied.Text, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 200", allowed.Text, StringComparison.Ordinal);
        Assert.Equal("cdn.example", dialer.Host);
        Assert.Equal(443, dialer.Port);
        Assert.Contains("GET /live", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        origin.Stop();
    }

    private static async Task<ConnectResult> ConnectAsync(IPEndPoint endpoint, string token, string host, int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(endpoint.Address, endpoint.Port);
        var request = "CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port
            + "\r\nProxy-Authorization: Bearer " + token + "\r\n\r\n";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[128];
        var read = await client.GetStream().ReadAsync(buffer);
        return new ConnectResult(client, Encoding.ASCII.GetString(buffer, 0, read));
    }

    private static VpnSnapshot Snapshot(bool enabled, string? token) =>
        new(enabled, true, false, "Blue Heron", "192.0.2.10:51820", enabled ? "192.0.2.20" : null, enabled ? 48732 : null, token);

    private sealed record ConnectResult(TcpClient Client, string Text);

    private sealed class OriginDialer(int port) : IVpnDialer
    {
        public string? Host { get; private set; }

        public int Port { get; private set; }

        public async Task<Stream> DialAsync(string host, int dialPort, CancellationToken cancellationToken)
        {
            Host = host;
            Port = dialPort;
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return new Owned(client.GetStream(), client);
        }

        private sealed class Owned(Stream inner, TcpClient client) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.ReadAsync(buffer, cancellationToken);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                inner.WriteAsync(buffer, offset, count, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.WriteAsync(buffer, cancellationToken);
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                    client.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
