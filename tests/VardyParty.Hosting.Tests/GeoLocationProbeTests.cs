using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class GeoLocationProbeTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task EnsureFreshAsync_WhenVpnIsConnected_ParsesCityRegionCountry()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"ip\":\"203.0.113.7\",\"city\":\"Marseille\",\"region\":\"Provence\",\"country_name\":\"France\"}"));
        var (probe, _, _) = NewProbe(handler);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.NotNull(probe.Current);
        Assert.Equal("203.0.113.7", probe.Current.Ip);
        Assert.Equal("Marseille, Provence, France", probe.Current.Label);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenVpnIsOff_MakesNoRequest()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"ip\":\"203.0.113.7\",\"city\":\"London\",\"country_name\":\"United Kingdom\"}"));
        var (probe, _, _) = NewProbe(handler, VpnConnectionState.Off);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(0, handler.Requests);
        Assert.Null(probe.Current);
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenVpnIsReconnecting_MakesNoRequest()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"ip\":\"203.0.113.7\",\"city\":\"London\",\"country_name\":\"United Kingdom\"}"));
        var (probe, _, _) = NewProbe(handler, VpnConnectionState.Reconnecting);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(0, handler.Requests);
        Assert.Null(probe.Current);
    }

    [Fact]
    public async Task CoordinatorChanged_WhenVpnTurnsOff_ClearsCachedLocationAndRaisesUpdated()
    {
        // Arrange
        var handler = new StubHandler(respond: _ => Json("{\"city\":\"Lyon\",\"country_name\":\"France\"}"));
        var state = VpnConnectionState.Connected;
        var (probe, _, coordinator) = NewProbe(handler, () => state);
        await probe.EnsureFreshAsync();
        Assert.Equal("Lyon, France", probe.Current?.Label);
        var updatesAfterClear = 0;
        probe.Updated += () => Interlocked.Increment(ref updatesAfterClear);

        // Act
        state = VpnConnectionState.Off;
        coordinator.Raise(c => c.Changed += null);
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Null(probe.Current);
        Assert.Equal(1, updatesAfterClear);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_WhenVpnTurnsOffMidRequest_DiscardsResult()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncStubHandler(async (_, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Json("{\"city\":\"Paris\",\"country_name\":\"France\"}");
        });
        var state = VpnConnectionState.Connected;
        var (probe, _, coordinator) = NewProbe(handler, () => state);

        // Act
        var inFlight = probe.EnsureFreshAsync();
        await started.Task;
        state = VpnConnectionState.Off;
        coordinator.Raise(c => c.Changed += null);
        release.SetResult();
        await inFlight;

        // Assert
        Assert.Null(probe.Current);
    }

    [Fact]
    public async Task EnsureFreshAsync_ErrorPayloadLeavesCurrentNull()
    {
        // Arrange
        var (probe, _, _) = NewProbe(new StubHandler(respond: _ => Json("{\"error\":true,\"reason\":\"Rate limited\"}")));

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
        var (probe, _, _) = NewProbe(handler);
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
        var (probe, _, _) = NewProbe(handler);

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
        var (probe, _, _) = NewProbe(new ThrowingHandler());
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
        var (probe, vpn, _) = NewProbe(handler);
        await probe.EnsureFreshAsync();
        Assert.Equal("Lille, France", probe.Current?.Label);

        // Act
        vpn.Raise(t => t.Changed += null);
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task EnsureFreshAsync_Success_RaisesUpdated()
    {
        // Arrange
        var (probe, _, _) = NewProbe(new StubHandler(respond: _ => Json("{\"city\":\"Metz\",\"country_name\":\"France\"}")));
        var raised = 0;
        probe.Updated += () => Interlocked.Increment(ref raised);

        // Act
        await probe.EnsureFreshAsync();

        // Assert
        Assert.Equal(1, raised);
        Assert.Equal("Metz, France", probe.Current?.Label);
    }

    private (GeoLocationProbe Probe, Mock<IVpnClientTransport> Vpn, Mock<IVpnCoordinator> Coordinator) NewProbe(
        HttpMessageHandler handler,
        VpnConnectionState state = VpnConnectionState.Connected) =>
        NewProbe(handler, () => state);

    private (GeoLocationProbe Probe, Mock<IVpnClientTransport> Vpn, Mock<IVpnCoordinator> Coordinator) NewProbe(
        HttpMessageHandler handler,
        Func<VpnConnectionState> readState)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(GeoLocationProbe.HttpName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        var vpn = _fixture.GetMock<IVpnClientTransport>();
        var coordinator = _fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.ConnectionState).Returns(readState);
        var probe = new GeoLocationProbe(
            factory.Object,
            vpn.Object,
            coordinator.Object,
            NullLogger<GeoLocationProbe>.Instance);
        return (probe, vpn, coordinator);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("no network");
    }
}
