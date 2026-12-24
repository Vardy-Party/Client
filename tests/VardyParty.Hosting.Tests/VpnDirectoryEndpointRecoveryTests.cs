using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Auth;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#215: when the local-service comes back on a different address, the VPN calls must find it again by themselves.
/// The VPN directory feeds its transport failures into the same consecutive-failure rule the play calls use.
/// </summary>
public sealed class VpnDirectoryEndpointRecoveryTests
{
    private const string OldUrl = "https://192.0.2.10:8756";
    private const string NewUrl = "https://192.0.2.77:8756";
    private const string SnapshotJson = "{\"enabled\":true,\"hasProfile\":true,\"exitReady\":true}";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- unit: what the directory tells the endpoint cache ----

    [Fact]
    public async Task GetAsync_WhenNothingAnswers_ReportsATransportFailureForTheUrlItUsed()
    {
        // Arrange
        var (sut, lan) = NewSutWithMockLan(_ => throw new HttpRequestException("refused", new SocketException(10061)));

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert
        Assert.IsType<HttpRequestException>(error);
        lan.Verify(l => l.ReportTransportFailure(OldUrl, It.IsAny<Exception?>()), Times.Once);
        lan.Verify(l => l.ReportServiceResponded(), Times.Never);
    }

    [Fact]
    public async Task GetAsync_WhenTheHttpClientTimesOut_ReportsATransportFailure()
    {
        // Arrange
        var (sut, lan) = NewSutWithMockLan(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

        // Act
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert
        lan.Verify(l => l.ReportTransportFailure(OldUrl, It.IsAny<Exception?>()), Times.Once);
    }

    [Fact]
    public async Task GetAsync_WhenTheCallerCancels_CountsNeitherAFailureNorAnAnswer()
    {
        // Arrange — shutting down or a superseded request says nothing about whether the service is there
        using var cts = new CancellationTokenSource();
        var (sut, lan) = NewSutWithMockLan(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("canceled", null, cts.Token);
        });

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        lan.Verify(l => l.ReportTransportFailure(It.IsAny<string>(), It.IsAny<Exception?>()), Times.Never);
        lan.Verify(l => l.ReportServiceResponded(), Times.Never);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GetAsync_WhenTheServiceAnswersWithAnyStatus_ReportsItResponded_AndNoFailure(HttpStatusCode status)
    {
        // Arrange
        var (sut, lan) = NewSutWithMockLan(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(SnapshotJson) }));

        // Act
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert
        lan.Verify(l => l.ReportServiceResponded(), Times.AtLeastOnce);
        lan.Verify(l => l.ReportTransportFailure(It.IsAny<string>(), It.IsAny<Exception?>()), Times.Never);
    }

    [Fact]
    public async Task GetAsync_WhenTheCertificateIsRefused_IsNotCountedAsAnUnreachableService()
    {
        // Arrange — a pin or TLS refusal is an answer: it must stay a refusal, never a reason to forget the endpoint
        var (sut, lan) = NewSutWithMockLan(_ => throw new HttpRequestException(
            HttpRequestError.SecureConnectionError, "certificate changed", new AuthenticationException("pin")));

        // Act
        var error = await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert
        Assert.IsType<HttpRequestException>(error);
        lan.Verify(l => l.ReportTransportFailure(It.IsAny<string>(), It.IsAny<Exception?>()), Times.Never);
    }

    // ---- business rules with the real endpoint cache ----

    [Fact]
    public async Task Directory_WhenNothingAnswersThreeTimesInARow_ForgetsTheEndpoint()
    {
        // Arrange
        var lan = NewRealLan(() => null);
        var sut = NewSut(lan, _ => throw new HttpRequestException("refused", new SocketException(10061)));

        // Act
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
        {
            await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        }

        // Assert
        Assert.Null(lan.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task Directory_WhenAnAnswerComesBetweenFailures_DoesNotForgetTheEndpoint()
    {
        // Arrange
        var answer = false;
        var lan = NewRealLan(() => null);
        var sut = NewSut(lan, _ => answer
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SnapshotJson) })
            : throw new HttpRequestException("refused", new SocketException(10061)));

        // Act
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        answer = true;
        await sut.GetAsync(CancellationToken.None);
        answer = false;
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));

        // Assert — 2 + 2 failures with an answer between never reach three in a row
        Assert.Equal(OldUrl, lan.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task Directory_WhenTheCertificateIsRefusedRepeatedly_KeepsTheEndpointAndThePin()
    {
        // Arrange
        var lan = NewRealLan(() => null);
        var sut = NewSut(lan, _ => throw new HttpRequestException(
            HttpRequestError.SecureConnectionError, "certificate changed", new AuthenticationException("pin")));

        // Act
        for (var i = 0; i < 6; i++)
        {
            await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        }

        // Assert
        Assert.Equal(OldUrl, lan.EndpointsForTests.LastGood);
    }

    // ---- e2e: the service moves while the VPN is on ----

    [Fact]
    public async Task Directory_WhenTheServiceReturnsOnAnotherAddress_ConvergesWithoutAnyUserAction()
    {
        // Arrange — a fake LAN: the service answers on the old address, then is gone, then answers on the new one
        var movedAway = false;
        var lan = NewRealLan(() => movedAway ? NewUrl : OldUrl);
        var requestedHosts = new System.Collections.Generic.List<string>();
        var sut = NewSut(lan, request =>
        {
            requestedHosts.Add(request.RequestUri!.Host);
            var answers = request.RequestUri.Host == "192.0.2.77" || (request.RequestUri.Host == "192.0.2.10" && !movedAway);
            return answers
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SnapshotJson) })
                : throw new HttpRequestException("refused", new SocketException(10061));
        });
        var before = await sut.GetAsync(CancellationToken.None);
        movedAway = true;

        // Act — keep polling as the VPN coordinator does; no VPN off/on, no restart
        VpnSnapshot? recovered = null;
        var attempts = 0;
        while (recovered is null && attempts < 10)
        {
            attempts++;
            try
            {
                recovered = await sut.GetAsync(CancellationToken.None);
            }
            catch (HttpRequestException)
            {
                // the old address no longer answers
            }
        }

        // Assert — a few failed polls (the endpoint rule), then the new address answers
        Assert.NotNull(before);
        Assert.NotNull(recovered);
        Assert.Equal(LocalLanPlayService.ConnectionFailuresBeforeInvalidate + 1, attempts);
        Assert.Equal("192.0.2.10", requestedHosts[0]);
        Assert.Equal(NewUrl, lan.EndpointsForTests.LastGood);
        Assert.Equal("192.0.2.77", requestedHosts[^1]);
    }

    private (VpnHttpDirectory Sut, Mock<ILocalLanPlayService> Lan) NewSutWithMockLan(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync(OldUrl);
        return (NewSut(lan.Object, respond), lan);
    }

    private VpnHttpDirectory NewSut(ILocalLanPlayService lan, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient(new StubHandler(respond)));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        return new VpnHttpDirectory(factory.Object, lan, tokens.Object, _fixture.Create<LocalServiceConnection>());
    }

    // ---- end to end: a different service on the LAN, then a trust reset (scenarios 2 and 4) ----

    [Fact]
    public async Task ADifferentCertificateOnTheLan_IsRefused_AndAfterATrustResetTheVpnCallsReachItByThemselves()
    {
        // Arrange — the pinned service is gone; another answers on a new address with another certificate.
        var pinned = new string('a', 64);
        var other = new string('b', 64);
        var store = new InMemoryLocalServiceTrustStore();
        store.Save(new LocalServicePin(pinned, "box", DateTimeOffset.UnixEpoch));
        var trust = new LocalServiceTrust(store);
        var announcements = new StaticLocalServiceAnnouncementSource();
        announcements.Set(new LocalServiceAnnouncement("192.0.2.77", $$"""
            {"type":"{{VardyParty.LocalService.Client.Discovery.DiscoveryProtocol.ResponseType}}","httpPort":5019,"httpsPort":8756,"certSha256":"{{other}}","instanceId":"box","capabilities":["play.stream"],"version":"1.2.0"}
            """));
        var lan = new LocalLanPlayService(
            new HttpClient(new StubHandler(_ => throw new InvalidOperationException("not used"))),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            localServiceTrust: trust,
            announcements: announcements)
        {
            DelayAsync = (_, _) => Task.CompletedTask,
            ProbeCertificate = (_, _, _) => Task.FromResult<string?>(other),
        };
        var asked = new System.Collections.Generic.List<string>();
        var sut = NewSut(lan, request =>
        {
            asked.Add(request.RequestUri!.GetLeftPart(UriPartial.Authority));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SnapshotJson) });
        });

        // Act — while it is refused, then after the user resets trust.
        var refused = await Record.ExceptionAsync(() => sut.GetAsync(CancellationToken.None));
        var pinWhileRefused = trust.Pin?.Sha256;
        var askedWhileRefused = asked.Count;
        trust.Reset();
        var recovered = await sut.GetAsync(CancellationToken.None);

        // Assert — a refusal reads as "no local service" (nothing sent, pin kept), and does not latch.
        Assert.True(VpnLocalServiceReachability.IsUnreachable(refused!));
        Assert.Equal(pinned, pinWhileRefused);
        Assert.Equal(0, askedWhileRefused);
        Assert.NotNull(recovered);
        Assert.Equal(new[] { NewUrl }, asked);
        Assert.Equal(other, trust.Pin?.Sha256);
    }

    private static LocalLanPlayService NewRealLan(Func<string?> discover)
    {
        var lan = new LocalLanPlayService(
            new HttpClient(new StubHandler(_ => throw new InvalidOperationException("not used"))),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance)
        {
            DiscoverOverrideForTests = _ => Task.FromResult(discover()),
            DelayAsync = (_, _) => Task.CompletedTask,
        };
        lan.EndpointsForTests.Remember(OldUrl, DateTimeOffset.UtcNow);
        return lan;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
