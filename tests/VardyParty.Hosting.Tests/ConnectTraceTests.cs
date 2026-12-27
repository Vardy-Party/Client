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
        var trace = new ConnectTrace(_log, "segments.fictional-lane.test", 443, TimeSpan.FromSeconds(30));
        var six = IPAddress.Parse("2001:db8::1");
        var four = IPAddress.Parse("192.0.2.9");

        // Act: IPv4 starts after IPv6, fails first, and IPv6 then connects.
        trace.Enter("dns");
        trace.Attempt(six);
        trace.Attempt(four);
        trace.AttemptEnded(four, new SocketException((int)SocketError.ConnectionRefused));
        Thread.Sleep(120);
        trace.AttemptEnded(six, null);
        trace.Failed(new IOException());

        // Assert
        var line = Assert.Single(_log.Lines);
        Assert.Matches(@"tcp:192\.0\.2\.9=\d{1,2}ms\(SocketException\)", line);
        Assert.Matches(@"tcp:2001:db8::1=\d{3,}ms\(connected\)", line);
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
        using var client = Client(Loopback(), TimeSpan.FromSeconds(30));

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
        var resolver = _fixture.GetMock<IHostNameResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(release.Task);
        using var client = Client(resolver.Object);
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetAsync("http://segments.fictional-lane.test/a.ts?token=secret", giveUp.Token));
        await Until(() => _log.Lines.Count > 0);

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
        using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        // Act
        var request = client.GetAsync($"https://segments.fictional-lane.test:{port}/a.ts", giveUp.Token);
        await Until(() => _log.Lines.Count > 0);
        var line = _log.Lines.FirstOrDefault() ?? "";
        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => request);

        // Assert
        Assert.Contains("last stage tls", line);
        Assert.Contains("tcp:127.0.0.1=", line);
        (await accepted).Dispose();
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
        using var client = Client(Loopback(), TimeSpan.FromMilliseconds(500));

        // Act
        var body = await client.GetStringAsync($"http://segments.fictional-lane.test:{port}/a.ts");
        await served;
        await Task.Delay(700);

        // Assert
        Assert.Equal("ok", body);
        Assert.Empty(_log.Lines);
    }

    private HttpClient Client(IHostNameResolver resolver, TimeSpan? slow = null) =>
        new(DualStackSocketsHttpHandler.Create(
            hostNameResolver: resolver,
            connectLogger: _log,
            slowConnect: slow ?? TimeSpan.FromMilliseconds(300)));

    private IHostNameResolver Loopback()
    {
        var resolver = _fixture.GetMock<IHostNameResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([IPAddress.Loopback]);
        return resolver.Object;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
            await Task.Delay(10);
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
