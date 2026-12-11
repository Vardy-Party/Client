using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The exit proxy reports each relayed connection to the peer tracker, and <see cref="LanVpnExitHost"/>
/// keeps one tracker per proxy start. These tests use real loopback sockets; the tracker is told that
/// loopback is "another device" where a count is wanted, because a real second address is not available.
/// </summary>
public sealed class VpnExitPeerWiringTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private DateTimeOffset _now = Start;

    private ExitPeerTracker NewTracker(bool loopbackIsAnotherDevice = true) =>
        new(() => _now, loopbackIsAnotherDevice ? _ => false : null);

    [Fact]
    public void TryGetRemoteAddress_WhenTheSocketIsAlreadyDisposed_ReturnsNullInsteadOfThrowing()
    {
        // Arrange
        var client = new TcpClient();
        client.Dispose();

        // Act
        var address = VpnExitProxy.TryGetRemoteAddress(client);

        // Assert
        Assert.Null(address);
    }

    [Fact]
    public void TryGetRemoteAddress_WhenTheSocketIsNotConnected_ReturnsNull()
    {
        // Arrange
        using var client = new TcpClient();

        // Act
        var address = VpnExitProxy.TryGetRemoteAddress(client);

        // Assert
        Assert.Null(address);
    }

    [Fact]
    public async Task ExitProxy_ReportsOneOpenedAndOneClosedPerRelayedConnection()
    {
        // Arrange
        var tracker = NewTracker();
        var dialer = new HoldOpenDialer();
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), dialer, peers: tracker);

        // Act
        var relay = await OpenRelayAsync(proxy);
        await WaitUntilAsync(() => tracker.Count == 1);
        var whileHeld = tracker.Count;
        await relay.DisposeAsync();
        await dialer.UpstreamClosed.WaitAsync(Patience);
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        await WaitUntilAsync(() =>
        {
            tracker.Refresh();
            return tracker.Count == 0;
        });

        // Assert — the window alone cannot clear a caller that still holds a connection, so
        // reaching zero proves Closed arrived for the one Opened.
        Assert.Equal(1, whileHeld);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public async Task ExitProxy_ReportsClosed_WhenTheUpstreamCopyEndsInAnError()
    {
        // Arrange
        var tracker = NewTracker();
        var dialer = new HoldOpenDialer(fault: true);
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), dialer, peers: tracker);

        // Act
        await using var relay = await OpenRelayAsync(proxy);
        await dialer.UpstreamClosed.WaitAsync(Patience);
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        await WaitUntilAsync(() =>
        {
            tracker.Refresh();
            return tracker.Count == 0;
        });

        // Assert
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public async Task ExitProxy_DoesNotCountACallerOnThisDevicesOwnAddress()
    {
        // Arrange — default tracker: loopback is this device (its own carrier dials the proxy this way).
        var tracker = NewTracker(loopbackIsAnotherDevice: false);
        await using var proxy = VpnExitProxy.Start(
            IPAddress.Loopback, 0, new FixedVpnProxyAuthenticator("t"), new HoldOpenDialer(), peers: tracker);

        // Act
        await using var relay = await OpenRelayAsync(proxy);
        await Task.Delay(300);

        // Assert
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public async Task LanHost_StopAsync_ClearsThePeersAndTellsListeners()
    {
        // Arrange
        var sut = NewHost(out _);
        var binding = await sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None);
        var raised = 0;
        sut.PeersChanged += () => Interlocked.Increment(ref raised);
        await using var relay = await OpenRelayAsync(binding);
        await WaitUntilAsync(() => sut.PeerCount == 1);
        var afterOpen = Volatile.Read(ref raised);

        // Act
        await sut.StopAsync();

        // Assert
        Assert.Equal(0, sut.PeerCount);
        Assert.True(Volatile.Read(ref raised) > afterOpen);
    }

    [Fact]
    public async Task LanHost_WhenRestarted_AConnectionClosingOnTheOldProxyDoesNotTouchTheNewCount()
    {
        // Arrange
        var sut = NewHost(out _);
        var dialer = new HoldOpenDialer();
        var first = await sut.StartAsync(dialer, "http://192.0.2.10:8756", CancellationToken.None);
        var oldRelay = await OpenRelayAsync(first);
        await WaitUntilAsync(() => sut.PeerCount == 1);

        // Act
        var second = await sut.StartAsync(dialer, "http://192.0.2.10:8756", CancellationToken.None);
        var afterRestart = sut.PeerCount;
        await using var newRelay = await OpenRelayAsync(second);
        await WaitUntilAsync(() => sut.PeerCount == 1);
        await oldRelay.DisposeAsync();
        await Task.Delay(300);

        // Assert
        Assert.Equal(0, afterRestart);
        Assert.Equal(1, sut.PeerCount);
        await sut.StopAsync();
    }

    [Fact]
    public async Task LanHost_Dispose_StopsTheProxy_AndStaysQuiet()
    {
        // Arrange
        var sut = NewHost(out _);
        var binding = await sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None);
        var raised = 0;
        sut.PeersChanged += () => Interlocked.Increment(ref raised);

        // Act
        sut.Dispose();
        sut.Dispose();
        var connect = async () =>
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, binding.Port);
        };

        // Assert
        await Assert.ThrowsAnyAsync<SocketException>(connect);
        Assert.Equal(0, sut.PeerCount);
        Assert.Equal(0, Volatile.Read(ref raised));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None));
    }

    [Fact]
    public async Task LanHost_WhenAStartIsOvertakenByAStop_StillReturnsTheBindingItStarted()
    {
        // Arrange
        var sut = NewHost(out _);

        // Act — the same outcome as losing the race, made deterministic: the proxy a Start returned
        // is stopped before the caller looks at the binding.
        var binding = await sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None);
        await sut.StopAsync();

        // Assert
        Assert.True(binding.Port > 0);
        Assert.False(string.IsNullOrEmpty(binding.CertSha256));
        Assert.Equal(0, sut.PeerCount);
    }

    [Fact]
    public async Task LanHost_WhenAStartIsOvertakenByALaterStart_ReturnsEachBindingAndKeepsOnlyTheLatest()
    {
        // Arrange
        var sut = NewHost(out _);
        var dialer = new HoldOpenDialer();

        // Act
        var first = await sut.StartAsync(dialer, "http://192.0.2.10:8756", CancellationToken.None);
        var second = await sut.StartAsync(dialer, "http://192.0.2.10:8756", CancellationToken.None);
        var connect = async () =>
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, first.Port);
        };

        // Assert
        Assert.NotEqual(first.Port, second.Port);
        Assert.NotEqual(first.CertSha256, second.CertSha256);
        await Assert.ThrowsAnyAsync<SocketException>(connect);
        await sut.StopAsync();
    }

    [Fact]
    public async Task LanHost_WhenStartAndStopRaceEachOther_NeverThrows_AndEndsStoppedWithNoPeers()
    {
        // Arrange
        var sut = NewHost(out _);
        var dialer = new HoldOpenDialer();

        // Act — a stress loop over the window the lock closes; Start must never throw because of the race.
        var workers = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            for (var n = 0; n < 60; n++)
            {
                if (i % 2 == 0)
                {
                    var binding = await sut.StartAsync(dialer, "http://192.0.2.10:8756", CancellationToken.None);
                    Assert.True(binding.Port > 0);
                }
                else
                {
                    await sut.StopAsync();
                }
            }
        })).ToArray();
        var failure = await Record.ExceptionAsync(() => Task.WhenAll(workers));
        await sut.StopAsync();

        // Assert
        Assert.Null(failure);
        Assert.Equal(0, sut.PeerCount);
        sut.Dispose();
    }

    [Fact]
    public async Task LanHost_WhenStartRacesDispose_OnlyThrowsObjectDisposed()
    {
        // Arrange
        var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        // Act
        for (var round = 0; round < 40; round++)
        {
            var sut = NewHost(out _);
            var start = Task.Run(async () =>
            {
                try
                {
                    await sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            });
            var dispose = Task.Run(sut.Dispose);
            await Task.WhenAll(start, dispose);
            Assert.Equal(0, sut.PeerCount);
        }

        // Assert
        Assert.Empty(failures);
    }
    [Fact]
    public async Task LanHost_LetsACallerLapseAfterItsWindow_AndTellsListeners()
    {
        // Arrange
        var sut = NewHost(out _);
        var binding = await sut.StartAsync(new HoldOpenDialer(), "http://192.0.2.10:8756", CancellationToken.None);
        var relay = await OpenRelayAsync(binding);
        await WaitUntilAsync(() => sut.PeerCount == 1);
        var lapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.PeersChanged += () =>
        {
            if (sut.PeerCount == 0)
            {
                lapsed.TrySetResult();
            }
        };

        // Act
        await relay.DisposeAsync();
        await Task.Delay(300);
        _now = Start + ExitPeerTracker.Window + TimeSpan.FromSeconds(1);
        await lapsed.Task.WaitAsync(Patience);

        // Assert — the host's own timer did the refresh; nothing here called Refresh.
        Assert.Equal(0, sut.PeerCount);
        await sut.StopAsync();
    }

    private LanVpnExitHost NewHost(out List<ExitPeerTracker> trackers)
    {
        var made = new List<ExitPeerTracker>();
        trackers = made;
        var lan = _fixture.GetMock<IVpnLanAddress>();
        lan.Setup(l => l.Select(It.IsAny<string>())).Returns("127.0.0.1");
        return new LanVpnExitHost(
            lan.Object,
            new FixedVpnProxyAuthenticator("t"),
            () =>
            {
                var tracker = NewTracker();
                made.Add(tracker);
                return tracker;
            });
    }

    private static Task<Stream> OpenRelayAsync(VpnExitProxy proxy) =>
        HttpConnectTunnel.DialAsync("127.0.0.1", proxy.LocalEndpoint.Port, "a.example", 443, "t", CancellationToken.None, proxy.CertSha256);

    private static Task<Stream> OpenRelayAsync(VpnExitBinding binding) =>
        HttpConnectTunnel.DialAsync(binding.Host, binding.Port, "a.example", 443, "t", CancellationToken.None, binding.CertSha256);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Patience);
        while (!condition())
        {
            await Task.Delay(20, cts.Token);
        }
    }

    private sealed class HoldOpenDialer(bool fault = false) : IVpnDialer
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the proxy disposes the upstream, which it does after reporting Closed.</summary>
        public Task UpstreamClosed => _closed.Task;

        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new BlockingStream(fault, () => _closed.TrySetResult()));
    }

    /// <summary>Reads wait until cancelled (or fail at once when <paramref name="fault"/>); writes are swallowed.</summary>
    private sealed class BlockingStream(bool fault, Action onDisposed) : Stream
    {
        protected override void Dispose(bool disposing)
        {
            onDisposed();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (fault)
            {
                await Task.Yield();
                throw new IOException("upstream reset");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
