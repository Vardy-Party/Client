using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class GeoLocationProbeTests
{
    [Fact]
    public async Task EnsureFreshAsync_ParsesCityRegionCountry()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"ip\":\"203.0.113.7\",\"city\":\"Marseille\",\"region\":\"Provence\",\"country_name\":\"France\"}"));
        var probe = NewProbe(handler);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.NotNull(probe.Current);
        Assert.Equal("203.0.113.7", probe.Current.Ip);
        Assert.Equal("Marseille, Provence, France", probe.Current.Label);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_ErrorPayloadLeavesCurrentNull()
    {
        // Arrange
        var probe = NewProbe(new StubHandler(respond: _ => Json("{\"error\":true,\"reason\":\"Rate limited\"}")));

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Null(probe.Current);
    }

    [Fact]
    public async Task EnsureFreshAsync_WithinTtl_DoesNotReprobe()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"city\":\"Lyon\",\"country_name\":\"France\"}"));
        var probe = NewProbe(handler);
        await probe.EnsureFreshAsync();
        Assert.Equal(1, handler.Requests);

        // Act
        await probe.EnsureFreshAsync();
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(1, handler.Requests);
        Assert.Equal("Lyon, France", probe.Current?.Label);
    }

    [Fact]
    public async Task EnsureFreshAsync_ConcurrentCalls_SingleFlight()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"city\":\"Nice\",\"country_name\":\"France\"}"));
        var probe = NewProbe(handler);

        // Act
        var first = probe.EnsureFreshAsync();
        var second = probe.EnsureFreshAsync();
        await Task.WhenAll(first, second);

        // Assert
        Assert.Same(first, second);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_NetworkFailure_RaisesUpdatedAndKeepsNull()
    {
        // Arrange
        var probe = NewProbe(new ThrowingHandler());
        var raised = 0;
        probe.Updated += () => Interlocked.Increment(ref raised);

        // Act
        await probe.EnsureFreshAsync();
        await probe.EnsureFreshAsync(); // stamped failure: no second request

        // Assert
        Assert.Null(probe.Current);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task VpnChanged_ClearsCachedLocation()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"city\":\"Lille\",\"country_name\":\"France\"}"));
        var vpn = new StubTransport();
        var probe = NewProbe(handler, vpn);
        await probe.EnsureFreshAsync();
        Assert.Equal("Lille, France", probe.Current?.Label);

        // Act
        vpn.RaiseChanged();
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_Success_RaisesUpdated()
    {
        // Arrange
        var probe = NewProbe(new StubHandler(respond: _ => Json("{\"city\":\"Metz\",\"country_name\":\"France\"}")));
        var raised = 0;
        probe.Updated += () => Interlocked.Increment(ref raised);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(1, raised);
        Assert.Equal("Metz, France", probe.Current?.Label);
    }

    private static GeoLocationProbe NewProbe(HttpMessageHandler handler, StubTransport? vpn = null) =>
        new(new StubFactory(handler), vpn ?? new StubTransport(), NullLogger<GeoLocationProbe>.Instance);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(GeoLocationProbe.HttpName, name);
            return new HttpClient(_handler, disposeHandler: false);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private int _requests;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(_respond(request));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            throw new HttpRequestException("no network");
        }
    }

    private sealed class StubTransport : IVpnClientTransport
    {
        public bool IsActive => false;

        public event Action? Changed;

        public Task<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void RaiseChanged() => Changed?.Invoke();
    }
}
