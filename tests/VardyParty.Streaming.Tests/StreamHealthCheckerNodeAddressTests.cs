using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Client#217: a segment connect that times out is CdnUnreachable (deferred) and the log names the node that did not answer.</summary>
public class StreamHealthCheckerNodeAddressTests
{
    private const string ManifestUrl = "http://streams.example.com/playlist.m3u8";
    private const string SegmentUrl = "http://segments.example.com/part-1.ts";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task CheckStreamHealth_WhenTheSegmentNodeNeverConnects_IsCdnUnreachableAndTheLogNamesTheNode()
    {
        // Arrange
        var logger = new CapturingLogger();
        var node = new SocketException((int)SocketError.TimedOut);
        node.Data[CdnReachabilityPolicy.ConnectAddressDataKey] = "192.0.2.77";
        var handler = new SegmentConnectFailsHandler(new HttpRequestException(HttpRequestError.ConnectionError, "connect", new OperationCanceledException("connect timed out", node)));
        var checker = new StreamHealthChecker(new HttpClient(handler), logger, Options.Create(_fixture.Create<StreamHealthSettings>()));

        // Act
        var result = await checker.CheckStreamHealthAsync(ManifestUrl, "http://player.example.com");

        // Assert — deferred, never dead; the address is in the log line
        Assert.Equal(StreamHealthStatus.CdnUnreachable, result.Status);
        Assert.Contains(logger.Lines, l => l.Contains("192.0.2.77", StringComparison.Ordinal) && l.Contains("segments.example.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckStreamHealth_WhenTheFailureCarriesNoAddress_TheLogSaysUnknown()
    {
        // Arrange
        var logger = new CapturingLogger();
        var handler = new SegmentConnectFailsHandler(new HttpRequestException(HttpRequestError.ConnectionError, "connect"));
        var checker = new StreamHealthChecker(new HttpClient(handler), logger, Options.Create(_fixture.Create<StreamHealthSettings>()));

        // Act
        var result = await checker.CheckStreamHealthAsync(ManifestUrl, "http://player.example.com");

        // Assert
        Assert.Equal(StreamHealthStatus.CdnUnreachable, result.Status);
        Assert.Contains(logger.Lines, l => l.Contains("node unknown", StringComparison.Ordinal));
    }

    private sealed class SegmentConnectFailsHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.ToString() == ManifestUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXTINF:10,\n" + SegmentUrl),
                });
            }

            return Task.FromException<HttpResponseMessage>(failure);
        }
    }

    private sealed class CapturingLogger : ILogger<StreamHealthChecker>
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                {
                    return _lines.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _lines.Add(formatter(state, exception));
            }
        }
    }
}
