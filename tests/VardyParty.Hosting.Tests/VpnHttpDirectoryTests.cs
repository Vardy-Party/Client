using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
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

    [Fact]
    public async Task GetAsync_WhenTheBodyIncludesTheReleaseFields_ReadsThem()
    {
        // Arrange — newer local-service (M3U8 #52) says why it ended the claim.
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"enabled\":false,\"hasProfile\":true,\"exitReady\":false,\"releaseReason\":\"owner-gone\",\"releasedAtUtc\":\"2026-12-05T18:00:00Z\"}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(snapshot);
        Assert.False(snapshot!.Enabled);
        Assert.Equal("owner-gone", snapshot.ReleaseReason);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero), snapshot.ReleasedAtUtc);
    }

    [Fact]
    public async Task GetAsync_WhenTheBodyHasNoReleaseFields_LeavesThemEmpty()
    {
        // Arrange — older local-service.
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"enabled\":false,\"hasProfile\":true,\"exitReady\":false}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(snapshot);
        Assert.Null(snapshot!.ReleaseReason);
        Assert.Null(snapshot.ReleasedAtUtc);
    }

    [Fact]
    public async Task StoreAsync_WhenConflictSaysExitInUse_ThrowsVpnExitInUseException()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.Conflict,
            "{\"error\":\"exit profile is in use\",\"exitDevice\":\"Blue Heron\"}")));

        // Act
        var error = await Assert.ThrowsAsync<VpnExitInUseException>(
            () => sut.StoreAsync("[Interface]\nPrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEE=\n", CancellationToken.None));

        // Assert
        Assert.Equal("Blue Heron", error.ExitDevice);
        Assert.Contains("in use", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunSelfTestAsync_WhenBodyIsOk_ReadsTheReport()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"ok\":true,\"viaVpn\":true,\"ip\":\"203.0.113.50\",\"hops\":[{\"id\":\"egress.probe\",\"ok\":true,\"detail\":\"203.0.113.50\"}]}")));

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);

        // Assert
        Assert.True(report.Ok);
        Assert.True(report.ViaVpn);
        Assert.Equal("203.0.113.50", report.Ip);
        Assert.Contains(report.Hops, h => h.Id == "egress.probe" && h.Ok);
    }

    [Fact]
    public async Task RunSelfTestAsync_WhenTheSavedEndpointNoLongerAnswers_ReadsAsIncomplete()
    {
        // Arrange - local-service was stopped; its cached address refuses the connection.
        var sut = NewSut(_ => throw new HttpRequestException("Connection refused"));

        // Act
        var text = VpnSelfTestStatus.Format(await sut.RunSelfTestAsync(CancellationToken.None));

        // Assert
        Assert.Equal(VpnSelfTestStatus.Incomplete, text);
    }

    [Fact]
    public async Task RunSelfTestAsync_WhenEndpointMissing_ReturnsClientSideConnectionFailure()
    {
        // Arrange — older LocalService without POST /vpn/self-test.
        var sut = NewSut(_ => Task.FromResult(Reply(HttpStatusCode.NotFound, "<html>not found</html>")));

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);

        // Assert
        Assert.False(report.Ok);
        Assert.Equal("connection.http", report.FailedHop);
        Assert.Contains("404", report.Error, StringComparison.Ordinal);
        Assert.Contains(report.Hops, h => h.Id == "connection.http" && !h.Ok);
    }

    [Fact]
    public async Task RunSelfTestAsync_WhenUnauthorized_ReturnsClientSideAuthFailure()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}")));

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);

        // Assert
        Assert.False(report.Ok);
        Assert.Equal("auth.token", report.FailedHop);
        Assert.Contains("401", report.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSelfTestAsync_When503IncludesHops_UsesServiceFailedHop()
    {
        // Arrange — LocalService returns hop JSON on 503; do not collapse to connection.http.
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.ServiceUnavailable,
            "{\"ok\":false,\"viaVpn\":false,\"failedHop\":\"exit.ready\",\"error\":\"exit owner has not marked the tunnel ready (or the owner tunnel dropped)\",\"hops\":[{\"id\":\"vpn.enabled\",\"ok\":true,\"detail\":null},{\"id\":\"exit.ready\",\"ok\":false,\"detail\":\"exit owner has not marked the tunnel ready (or the owner tunnel dropped)\"}]}")));

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);

        // Assert
        Assert.False(report.Ok);
        Assert.Equal("exit.ready", report.FailedHop);
        Assert.Contains("owner", report.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(report.Hops, h => h.Id == "exit.ready" && !h.Ok);
    }

    [Fact]
    public async Task GetAsync_WhenFirstReplyIs401_RefreshesTheTokenAndRetries()
    {
        // Arrange
        var calls = 0;
        string? secondAuth = null;
        var sut = NewSut(request =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(Reply(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}"));
            }

            secondAuth = request.Headers.Authorization?.Parameter;
            return Task.FromResult(Reply(
                HttpStatusCode.OK,
                "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"listenHost\":\"192.0.2.20\",\"listenPort\":48732,\"tunnelToken\":\"tunnel-token\"}"));
        });
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), true))
            .ReturnsAsync("fresh-token");

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.Equal(2, calls);
        Assert.Equal("fresh-token", secondAuth);
        Assert.True(snapshot!.ExitReady);
        tokens.Verify(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), true), Times.Once);
    }

    [Fact]
    public async Task GetAsync_WhenStill401AfterRefresh_ThrowsVpnAuthException()
    {
        // Arrange
        var calls = 0;
        var sut = NewSut(_ =>
        {
            calls++;
            return Task.FromResult(Reply(HttpStatusCode.Unauthorized, "{\"error\":\"unauthorized\"}"));
        });

        // Act
        var error = await Assert.ThrowsAsync<VpnAuthException>(() => sut.GetAsync(CancellationToken.None));

        // Assert — exactly one retry; still an InvalidOperationException for old callers.
        Assert.Equal(2, calls);
        Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.Contains("401", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSelfTestAsync_WhenFirstReplyIs401_RefreshesTheTokenAndRetries()
    {
        // Arrange
        var calls = 0;
        var sut = NewSut(_ =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? Reply(HttpStatusCode.Unauthorized, "")
                : Reply(HttpStatusCode.OK, "{\"ok\":true,\"viaVpn\":true,\"ip\":\"203.0.113.50\",\"hops\":[{\"id\":\"egress.probe\",\"ok\":true}]}"));
        });

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);

        // Assert
        Assert.Equal(2, calls);
        Assert.True(report.Ok);
    }

    [Fact]
    public async Task RunSelfTestAsync_ARefusedExitFromTheService_ReadsAsItsOwnDiagnosticsLine()
    {
        // Arrange — the 200/503 body local-service writes: a code-prefixed detail and the additive hop reason
        const string body = "{\"ok\":false,\"viaVpn\":true,\"failedHop\":\"egress.probe\","
            + "\"error\":\"egress-same-network: reworded refusal\","
            + "\"hops\":[{\"id\":\"egress.probe\",\"ok\":false,\"detail\":\"egress-same-network: reworded refusal\",\"reason\":\"egress-same-network\"}]}";
        var sut = NewSut(_ => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, body)));

        // Act
        var report = await sut.RunSelfTestAsync(CancellationToken.None);
        var line = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.Equal("VPN self-test failed at egress.probe: " + VardyParty.Kernel.VpnRefusalText.EgressSameNetworkText, line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tunnel-token-1")]
    public async Task EnableAsync_SendsTheHeldTunnelTokenOnlyWhenThereIsOne(string? held)
    {
        // Arrange — local-service rotates an enabled claim only for the token it issued.
        HttpRequestMessage? seen = null;
        var sut = NewSut(request =>
        {
            seen = request;
            return Task.FromResult(Reply(HttpStatusCode.OK, "{\"enabled\":true,\"tunnelToken\":\"tunnel-token-1\"}"));
        });

        // Act
        await sut.EnableAsync("192.0.2.20", 48732, CancellationToken.None, tunnelToken: held);

        // Assert
        Assert.Equal("/vpn/enable", seen!.RequestUri!.AbsolutePath);
        var sent = seen.Headers.TryGetValues(VpnProtocol.TunnelTokenHeader, out var values) ? Assert.Single(values) : null;
        Assert.Equal(held, sent);
    }

    [Fact]
    public async Task DisableOwnClaimAsync_ReleasesTheClaimWithTheTunnelTokenHeader()
    {
        // Arrange — VPN off / app backgrounded on the exit device: release with proof of ownership.
        HttpRequestMessage? seen = null;
        string? body = null;
        var sut = NewSut(async request =>
        {
            seen = request;
            body = await request.Content!.ReadAsStringAsync();
            return Reply(HttpStatusCode.OK, "{\"enabled\":false}");
        });

        // Act
        await sut.DisableOwnClaimAsync("tunnel-token-1", CancellationToken.None);

        // Assert
        Assert.NotNull(seen);
        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Equal("/vpn/disable", seen.RequestUri!.AbsolutePath);
        Assert.Equal("tunnel-token-1", Assert.Single(seen.Headers.GetValues(VpnProtocol.TunnelTokenHeader)));
        Assert.Contains("\"takeover\":false", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportExitStageAsync_PostsTheSharedStageNamesWithTheTunnelToken()
    {
        // Arrange
        HttpRequestMessage? seen = null;
        string? body = null;
        var sut = NewSut(async request =>
        {
            seen = request;
            body = await request.Content!.ReadAsStringAsync();
            return Reply(HttpStatusCode.OK, "{}");
        });

        // Act
        await sut.ReportExitStageAsync(
            "tunnel-token-1",
            new VpnPhaseStatus(VpnPhase.Failed, VpnPhase.HandshakeInitiated, "no reply"),
            CancellationToken.None);

        // Assert
        Assert.Equal("/vpn/stage", seen!.RequestUri!.AbsolutePath);
        Assert.Equal("tunnel-token-1", Assert.Single(seen.Headers.GetValues(VpnProtocol.TunnelTokenHeader)));
        Assert.Contains("\"stage\":\"failed\"", body, StringComparison.Ordinal);
        Assert.Contains("\"failedAt\":\"handshake-initiated\"", body, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"no reply\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetAsync_ReadsTheExitDevicesStage()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(
            HttpStatusCode.OK,
            "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true,\"exitDevice\":\"Good Eel\",\"exitStage\":{\"stage\":\"handshake-complete\",\"atUtc\":\"2026-12-06T18:41:11Z\"}}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        var phase = snapshot!.ExitStage!.ToPhaseStatus(snapshot.ExitDevice);
        Assert.Equal(new VpnPhaseStatus(VpnPhase.HandshakeComplete, ExitDevice: "Good Eel"), phase);
    }

    [Fact]
    public async Task GetAsync_FromAnOlderLocalServiceWithoutExitStage_LeavesItEmpty()
    {
        // Arrange
        var sut = NewSut(_ => Task.FromResult(Reply(HttpStatusCode.OK, "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true}")));

        // Act
        var snapshot = await sut.GetAsync(CancellationToken.None);

        // Assert
        Assert.Null(snapshot!.ExitStage);
    }

    [Fact]
    public void SetUseVpn_DrivesTheVpnOffFlagOnThisDevicesPlayCalls()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var sut = new VpnHttpDirectory(
            _fixture.GetMock<IHttpClientFactory>().Object,
            _fixture.GetMock<ILocalLanPlayService>().Object,
            _fixture.GetMock<IAuthTokenProvider>().Object,
            connection);
        var initially = connection.WantsVpn;

        // Act
        sut.SetUseVpn(false);
        var off = connection.WantsVpn;
        sut.SetUseVpn(true);

        // Assert
        Assert.True(initially);
        Assert.False(off);
        Assert.True(connection.WantsVpn);
    }

    [Theory]
    [InlineData("503")]
    [InlineData("403")]
    [InlineData("401-twice")]
    [InlineData("not-json")]
    [InlineData("not-signed-in")]
    [InlineData("tls-refusal")]
    [InlineData("pin-refusal")]
    public async Task GetAsync_WhenTheServiceAnswersAndRefuses_IsNotMarkedUnreachable(string refusal)
    {
        // Arrange
        var sut = NewSut(request => refusal switch
        {
            "503" => Task.FromResult(Reply(HttpStatusCode.ServiceUnavailable, "{\"error\":\"busy\"}")),
            "403" => Task.FromResult(Reply(HttpStatusCode.Forbidden, "{\"error\":\"not running as its service account\"}")),
            "401-twice" => Task.FromResult(Reply(HttpStatusCode.Unauthorized, "")),
            "not-json" => Task.FromResult(Reply(HttpStatusCode.OK, "<html>sign in to the network</html>")),
            "tls-refusal" => Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.SecureConnectionError, "tls")),
            "pin-refusal" => Task.FromException<HttpResponseMessage>(new HttpRequestException("pin mismatch", new AuthenticationException("The remote certificate is invalid."))),
            _ => Task.FromResult(Reply(HttpStatusCode.OK, "{}")),
        });
        if (refusal == "not-signed-in")
        {
            _fixture.GetMock<IAuthTokenProvider>()
                .Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
                .ReturnsAsync((string?)null);
        }

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert — the service is there and answered: never "no local service".
        Assert.NotNull(error);
        Assert.False(VpnLocalServiceReachability.IsUnreachable(error!));
        Assert.Equal(refusal == "401-twice", error is VpnAuthException);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("reset")]
    [InlineData("timeout")]
    [InlineData("no-base-url")]
    public async Task GetAsync_WhenNothingAnswers_IsMarkedUnreachable(string failure)
    {
        // Arrange
        var sut = NewSut(request => failure switch
        {
            "refused" => Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException())),
            "reset" => Task.FromException<HttpResponseMessage>(new IOException("reset", new SocketException())),
            "timeout" => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timed out")),
            _ => Task.FromResult(Reply(HttpStatusCode.OK, "{}")),
        });
        if (failure == "no-base-url")
        {
            _fixture.GetMock<ILocalLanPlayService>()
                .Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((string?)null);
        }

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert
        Assert.NotNull(error);
        Assert.True(VpnLocalServiceReachability.IsUnreachable(error!));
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
