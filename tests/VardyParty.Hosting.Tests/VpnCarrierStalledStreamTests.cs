using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#185: one exit-side stream that does not take its data must not stall the websocket every relayed
/// connection shares. A real carrier and websocket; the exit's streams are stand-ins.
/// </summary>
public sealed class VpnCarrierStalledStreamTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact(Timeout = 30000)]
    public async Task AStreamThatTakesNothing_DoesNotHoldUpTheOthers_AndIsDroppedWhenItsQueueFills()
    {
        // Arrange
        var stuck = new ExitStream(takesData: false);
        var healthy = new ExitStream(takesData: true);
        await using var relay = await Relay.StartAsync(_fixture, stuck, healthy);
        await relay.OpenAsync(1);
        await relay.OpenAsync(2);

        // Act - fill the stuck link's queue past its bound, then send to the healthy one.
        for (var i = 0; i < VpnRelayLink.QueuedFrames + 2; i++)
        {
            await relay.SendDataAsync(1, [1]);
        }

        await relay.SendDataAsync(2, [7, 8, 9]);
        var closed = await relay.NextTextAsync("close");

        // Assert
        Assert.Equal([7, 8, 9], await healthy.Received(3));
        Assert.Equal(1, closed);
        await stuck.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 30000)]
    public async Task DataSentBeforeAClose_IsStillWritten()
    {
        // Arrange
        var exit = new ExitStream(takesData: true);
        await using var relay = await Relay.StartAsync(_fixture, exit);
        await relay.OpenAsync(1);

        // Act
        await relay.SendDataAsync(1, [1, 2]);
        await relay.SendDataAsync(1, [3]);
        await relay.SendTextAsync(new { t = "close", id = 1 });
        await exit.Disposed.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal([1, 2, 3], await exit.Received(3));
    }

    /// <summary>An exit-side connection: never readable; its writes are recorded, or never finish.</summary>
    private sealed class ExitStream(bool takesData) : Stream
    {
        private readonly List<byte> _written = [];
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Disposed => _disposed.Task;

        public async Task<byte[]> Received(int count)
        {
            for (var i = 0; i < 500; i++)
            {
                lock (_written)
                {
                    if (_written.Count >= count)
                        return [.. _written];
                }

                await Task.Delay(10);
            }

            lock (_written)
                return [.. _written];
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!takesData)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            lock (_written)
                _written.AddRange(buffer.ToArray());
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _disposed.Task.WaitAsync(cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing) => _disposed.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A carrier connected to a stand-in local-service, with the exit dialled directly.</summary>
    private sealed class Relay(HttpListener listener, VpnTunnelCarrier carrier, WebSocket server) : IAsyncDisposable
    {
        private readonly byte[] _buffer = new byte[4096];

        public static async Task<Relay> StartAsync(IFixture fixture, params Stream[] exits)
        {
            var dialer = fixture.GetMock<IVpnDialer>();
            for (var i = 0; i < exits.Length; i++)
            {
                var exit = exits[i];
                var host = $"host{i + 1}.example";
                dialer.Setup(d => d.DialAsync(host, 443, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(exit);
            }

            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/vpn/tunnel/");
            listener.Start();
            var accepted = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                return (await context.AcceptWebSocketAsync(null)).WebSocket;
            });
            var carrier = new VpnTunnelCarrier();
            await carrier.StartAsync(
                new VpnCarrierRequest(
                    new Uri($"ws://127.0.0.1:{port}/vpn/tunnel/"), "", "conn-1", "127.0.0.1", 1, "",
                    LocalExit: dialer.Object),
                CancellationToken.None);
            return new Relay(listener, carrier, await accepted.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        public async Task OpenAsync(int id)
        {
            await SendTextAsync(new { t = "open", id, host = $"host{id}.example", port = 443 });
            await NextTextAsync("opened");
        }

        public Task SendTextAsync(object frame) => server.SendAsync(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame)), WebSocketMessageType.Text, true, CancellationToken.None);

        public Task SendDataAsync(int id, byte[] payload) => server.SendAsync(
            VpnRelayFrames.EncodeData(id, payload), WebSocketMessageType.Binary, true, CancellationToken.None);

        /// <summary>The id of the next text frame of <paramref name="kind"/>.</summary>
        public async Task<int> NextTextAsync(string kind)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var received = await server.ReceiveAsync(_buffer, deadline.Token);
                if (received.MessageType != WebSocketMessageType.Text)
                    continue;
                using var frame = JsonDocument.Parse(Encoding.UTF8.GetString(_buffer, 0, received.Count));
                if (frame.RootElement.GetProperty("t").GetString() == kind)
                    return frame.RootElement.GetProperty("id").GetInt32();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await carrier.StopAsync();
            server.Dispose();
            listener.Close();
        }
    }
}