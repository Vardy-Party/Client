using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#392: a tunnel stream is closed once. On Android, closing an SslStream twice at once frees a GC handle
/// twice (dotnet/runtime#137872).
/// </summary>
public sealed class VpnTunnelStreamCloseTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void ClosingFromManyThreads_ClosesTheTlsStreamOnce()
    {
        // Arrange
        var inner = new CountingStream(Stream.Null);
        var sut = new HttpConnectTunnel.OwnedTcpStream(inner, new TcpClient());
        var callers = 2 + _fixture.Create<int>() % 6;
        using var together = new Barrier(callers);
        var threads = Enumerable.Range(0, callers)
            .Select(_ => new Thread(() =>
            {
                together.SignalAndWait();
                sut.Dispose();
            }))
            .ToList();

        // Act
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        // Assert
        Assert.Equal(1, inner.Closes);
    }

    [Fact]
    public async Task AnAsyncCloseThenAClose_ClosesTheTlsStreamOnce()
    {
        // Arrange
        var inner = new CountingStream(Stream.Null);
        var sut = new HttpConnectTunnel.OwnedTcpStream(inner, new TcpClient());

        // Act
        await sut.DisposeAsync();
        sut.Dispose();

        // Assert
        Assert.Equal(1, inner.Closes);
    }

    [Fact]
    public async Task ADroppedRelayLink_ClosesItsTunnelOnce_AndTheFarEndSeesIt()
    {
        // Arrange: a relay link over a real socket, with its writer running.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var far = await listener.AcceptTcpClientAsync();
        var inner = new CountingStream(client.GetStream());
        // The outer count shows when both closers (the drop and the writer) have come through.
        var asked = new CountingStream(new HttpConnectTunnel.OwnedTcpStream(inner, client), expected: 2);
        var link = new VpnRelayLink(asked, () => { });
        var payload = _fixture.CreateMany<byte>(32).ToArray();
        link.TryQueue(payload);
        var received = new byte[payload.Length];
        await far.GetStream().ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        // Act: the drop closes the stream while cancelling the writer, which closes it too.
        link.Dispose();
        var end = await far.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        await asked.ReachedExpected.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(payload, received);
        Assert.Equal(0, end);
        Assert.Equal(1, inner.Closes);
    }

    private sealed class CountingStream(Stream inner, int expected = 1) : Stream
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _closes;

        public Task ReachedExpected => _reached.Task;

        public int Closes => Volatile.Read(ref _closes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var closes = Interlocked.Increment(ref _closes);
                inner.Dispose();
                if (closes >= expected)
                {
                    _reached.TrySetResult();
                }
            }
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            return ValueTask.CompletedTask;
        }
    }
}
