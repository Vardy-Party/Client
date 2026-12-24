using System;
using System.IO;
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
/// Client#286 end to end: the real play client and VPN directory sharing one endpoint cache, so the same failure
/// counts the same on both.
/// </summary>
public sealed class LocalServiceNoAnswerBothPathsTests
{
    private const string Url = "https://192.0.2.10:8756";
    private const string Match = "https://streams.example.test/match";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ARefusedCertificate_OnEitherPath_NeverForgetsTheEndpoint()
    {
        // Arrange
        var (play, vpn, lan) = NewBoth(() => new HttpRequestException(
            HttpRequestError.SecureConnectionError, "pin refused", new AuthenticationException("pin")));

        // Act — more failures on each path than the rule needs.
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
        {
            await Record.ExceptionAsync(() => play());
            await Record.ExceptionAsync(() => vpn());
        }

        // Assert
        Assert.Equal(Url, lan.EndpointsForTests.LastGood);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResetConnection_OnEitherPathAlone_ForgetsTheEndpoint(bool playPath)
    {
        // Arrange
        var (play, vpn, lan) = NewBoth(() => new HttpRequestException(
            "sending failed", new IOException("reset", new SocketException((int)SocketError.ConnectionReset))));
        var call = playPath ? play : vpn;

        // Act
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
        {
            await Record.ExceptionAsync(() => call());
        }

        // Assert
        Assert.Null(lan.EndpointsForTests.LastGood);
    }

    private (Func<Task> Play, Func<Task> Vpn, LocalLanPlayService Lan) NewBoth(Func<Exception> failure)
    {
        var lan = new LocalLanPlayService(
            new HttpClient(new FailingHandler(failure)),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance)
        {
            DiscoverOverrideForTests = _ => Task.FromResult<string?>(null),
            DelayAsync = (_, _) => Task.CompletedTask,
        };
        lan.EndpointsForTests.Remember(Url, DateTimeOffset.UtcNow);
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(new FailingHandler(failure)));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan, tokens.Object, _fixture.Create<LocalServiceConnection>());
        return (() => lan.ResolveM3U8UrlAsync(Match), () => directory.GetAsync(CancellationToken.None), lan);
    }

    private sealed class FailingHandler(Func<Exception> failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw failure();
    }
}
