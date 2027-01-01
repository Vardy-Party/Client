using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>A slow or failed connection says which stage held it up (Client#217).</summary>
public class ConnectTraceTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LineLogger _log = new();
    // The slow line is written when a test says so: after the stage it is about has been reached.
    private readonly HandTime _time = new();

    [Fact]
    public void AQuickConnection_SaysNothing()
    {
        // Arrange
        var trace = new ConnectTrace(_log, "segments.fictional-lane.test", 443, TimeSpan.FromSeconds(30));

        // Act
        trace.Enter("dns");
        trace.Attempt(IPAddress.Parse("192.0.2.10"));
        trace.Succeeded();

        // Assert
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public void AFailedConnection_NamesTheStageAndTheAddress()
    {
        // Arrange
        var trace = new ConnectTrace(_log, "segments.fictional-lane.test", 443, TimeSpan.FromSeconds(30));

        // Act
        trace.Enter("dns");
        trace.Attempt(IPAddress.Parse("192.0.2.10"));
        trace.AttemptEnded(IPAddress.Parse("192.0.2.10"), new SocketException((int)SocketError.TimedOut));
        trace.Failed(new OperationCanceledException());

        // Assert
        var line = Assert.Single(_log.Lines);
        Assert.Contains("segments.fictional-lane.test:443 OperationCanceledException", line);
        Assert.Contains("tcp:192.0.2.10=", line);
    }

    [Fact]
    public void RacingAddresses_AreEachTimedAndGivenTheirOwnOutcome()
    {
        // Arrange
        var trace = new ConnectTrace(_log, "segments.fictional-lane.test", 443, TimeSpan.FromSeconds(30), _time);
        var six = IPAddress.Parse("2001:db8::1");
        var four = IPAddress.Parse("192.0.2.9");

        // Act: IPv4 starts after IPv6, fails first, and IPv6 then connects.
        trace.Enter("dns");
        trace.Attempt(six);
        trace.Attempt(four);
        trace.AttemptEnded(four, new SocketException((int)SocketError.ConnectionRefused));
        _time.Advance(TimeSpan.FromMilliseconds(120));
        trace.AttemptEnded(six, null);
        trace.Failed(new IOException());

        // Assert
        var line = Assert.Single(_log.Lines);
        Assert.Matches(@"tcp:192\.0\.2\.9=0ms\(SocketException\)", line);
        Assert.Matches(@"tcp:2001:db8::1=120ms\(connected\)", line);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(600)]
    public async Task ATlsHandshakeThatFails_IsReportedAsAFailure(int afterMilliseconds)
    {
        // Arrange: a server that accepts and then answers with something that is not TLS.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            await Task.Delay(afterMilliseconds);
            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n"));
            await Task.Delay(200);
        });
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = Client(Loopback());

        // Act
        await Assert.ThrowsAnyAsync<HttpRequestException>(
            () => client.GetAsync($"https://segments.fictional-lane.test:{port}/a.ts"));
        await served;

        // Assert
        var line = Assert.Single(_log.Lines);
        Assert.Contains("tls failed", line);
        Assert.Contains("tls=", line);
    }

    [Fact]
    public async Task SlowDns_IsReportedWhileStillWaiting_EvenAfterTheRequestGaveUp()
    {
        // Arrange: the resolver does not answer until released.
        var release = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = _fixture.GetMock<IHostNameResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                asked.TrySetResult();
                return release.Task;
            });
        using var client = Client(resolver.Object);
        using var giveUp = new CancellationTokenSource();

        // Act
        var request = client.GetAsync("http://segments.fictional-lane.test/a.ts?token=secret", giveUp.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        _time.FireTimers();

        // Assert
        var line = Assert.Single(_log.Lines);
        Assert.Contains("last stage dns", line);
        Assert.DoesNotContain("secret", line);
        release.SetException(new SocketException((int)SocketError.HostNotFound));
    }

    [Fact]
    public async Task ATlsHandshakeThatNeverAnswers_IsReportedAsTls()
    {
        // Arrange: a server that accepts and says nothing.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = listener.AcceptTcpClientAsync();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = Client(Loopback());
        using var giveUp = new CancellationTokenSource();

        // Act
        var request = client.GetAsync($"https://segments.fictional-lane.test:{port}/a.ts", giveUp.Token);
        using var server = await accepted.WaitAsync(TimeSpan.FromSeconds(20));
        // The client's hello has arrived, so the handshake is under way.
        await server.GetStream().ReadExactlyAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        _time.FireTimers();
        var line = Assert.Single(_log.Lines);
        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => request);

        // Assert
        Assert.Contains("last stage tls", line);
        Assert.Contains("tcp:127.0.0.1=", line);
    }

    [Fact]
    public async Task AConnectionThatOpensQuickly_SaysNothing()
    {
        // Arrange
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var buffer = new byte[2048];
            _ = await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"));
        });
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = Client(Loopback());

        // Act
        var body = await client.GetStringAsync($"http://segments.fictional-lane.test:{port}/a.ts");
        await served;
        _time.FireTimers();

        // Assert
        Assert.Equal("ok", body);
        Assert.Empty(_log.Lines);
    }

    private HttpClient Client(IHostNameResolver resolver) =>
        new(DualStackSocketsHttpHandler.Create(
            hostNameResolver: resolver,
            connectLogger: _log,
            connectTime: _time));

    private IHostNameResolver Loopback()
    {
        var resolver = _fixture.GetMock<IHostNameResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([IPAddress.Loopback]);
        return resolver.Object;
    }

    /// <summary>A clock that moves, and timers that fire, only when the test says.</summary>
    private sealed class HandTime : TimeProvider
    {
        private readonly List<HandTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new HandTimer(callback, state);
            lock (_timers)
                _timers.Add(timer);
            return timer;
        }

        public void FireTimers()
        {
            List<HandTimer> timers;
            lock (_timers)
                timers = _timers.ToList();
            Assert.NotEmpty(timers);
            foreach (var timer in timers)
                timer.Fire();
        }

        private sealed class HandTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!Volatile.Read(ref _disposed))
                    callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

            public void Dispose() => Volatile.Write(ref _disposed, true);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class LineLogger : ILogger
    {
        private readonly List<string> _lines = [];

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
