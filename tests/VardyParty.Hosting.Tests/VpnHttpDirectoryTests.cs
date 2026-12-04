using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnHttpDirectoryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task GetAsync_WhenTheBodyIsNotJson_ThrowsAnInvalidOperationException()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(HttpStatusCode.OK, "<html>sign in to the network</html>")));

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.GetAsync(CancellationToken.None));

        // Assert
        Assert.Equal("local-service returned an invalid VPN response.", error.Message);
    }

    [Fact]
    public async Task GetAsync_WhenTheHttpClientTimesOut_ThrowsAnHttpRequestException()
    {
        // Arrange — HttpClient reports its own timeout as a cancellation while
        // the caller's token is still live.
        var sut = NewSut(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

        // Act
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => sut.GetAsync(CancellationToken.None));

        // Assert
        Assert.Equal("local-service did not respond in time.", error.Message);
    }

    [Fact]
    public async Task GetAsync_WhenTheCallerCancels_StillThrowsOperationCanceled()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var sut = NewSut(request =>
        {
            cts.Cancel();
            throw new TaskCanceledException("canceled", null, cts.Token);
        });

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task GetAsync_WhenTheBodyIsASnapshot_ReadsIt()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"listenHost\":\"192.0.2.20\",\"listenPort\":48732,\"tunnelToken\":\"tunnel-token\"}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Enabled);
        Assert.Equal("192.0.2.20", snapshot.ListenHost);
        Assert.Equal(48732, snapshot.ListenPort);
    }

    [Fact]
    public async Task GetAsync_WhenTheBodyIncludesCarrierConnected_ReadsIt()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"listenHost\":\"192.0.2.20\",\"listenPort\":48732,\"tunnelToken\":\"tunnel-token\",\"carrierConnected\":false}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(snapshot);
        Assert.Equal(false, snapshot!.CarrierConnected);
    }

    private VpnHttpDirectory NewSut(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new StubHandler(respond)));
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("http://192.0.2.10:8756");
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync("access-token");
        return new VpnHttpDirectory(
            factory.Object,
            lan.Object,
            tokens.Object,
            _fixture.Create<LocalServiceConnection>());
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            respond(request);
    }
}
