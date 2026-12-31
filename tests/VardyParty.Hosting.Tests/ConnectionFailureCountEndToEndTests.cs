using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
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
/// Client#462 end to end: the VPN directory, the availability monitor and the play path each hold their own play
/// client over one shared hub, as the app's container builds them.
/// </summary>
public sealed class ConnectionFailureCountEndToEndTests
{
    private const string Url = "https://192.0.2.10:8756";
    private const string Match = "https://streams.example.test/match";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly V2HarvestHub _hub = new();

    [Fact]
    public async Task VpnFailuresBeforeAnAnsweredPlay_DoNotForgetTheEndpoint_OnTheNextVpnFailure()
    {
        // Arrange
        var vpn = NewDirectory(NewClient());
        var play = NewClient();
        play.EndpointsForTests.Remember(Url, DateTimeOffset.UtcNow);
        for (var i = 1; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            await Record.ExceptionAsync(() => vpn.GetAsync(CancellationToken.None));
        await play.ResolveM3U8UrlAsync(Match);

        // Act
        await Record.ExceptionAsync(() => vpn.GetAsync(CancellationToken.None));

        // Assert
        Assert.Equal(Url, play.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task ReturningToTheApp_StartsTheVpnPathsCountFromNone()
    {
        // Arrange
        var lan = NewClient();
        var vpn = NewDirectory(lan);
        lan.EndpointsForTests.Remember(Url, DateTimeOffset.UtcNow);
        for (var i = 1; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            await Record.ExceptionAsync(() => vpn.GetAsync(CancellationToken.None));
        using var monitor = new LocalLanServiceAvailabilityMonitor(
            NewClient(), NullLogger<LocalLanServiceAvailabilityMonitor>.Instance);
        monitor.SetForeground(false);
        monitor.SetForeground(true);

        // Act
        await Record.ExceptionAsync(() => vpn.GetAsync(CancellationToken.None));

        // Assert
        Assert.Equal(Url, lan.EndpointsForTests.LastGood);
    }

    private LocalLanPlayService NewClient() =>
        new(
            new HttpClient(new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"url":"https://cdn.example.test/live.m3u8"}""", Encoding.UTF8, "application/json"),
            })),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            mpHub: _hub)
        {
            DiscoverOverrideForTests = _ => Task.FromResult<string?>(null),
            DelayAsync = (_, _) => Task.CompletedTask,
        };

    private VpnHttpDirectory NewDirectory(ILocalLanPlayService lan)
    {
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(new StubHandler(() => throw new HttpRequestException(
            "sending failed", new IOException("reset", new SocketException((int)SocketError.ConnectionReset))))));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        return new VpnHttpDirectory(factory.Object, lan, tokens.Object, _fixture.Create<LocalServiceConnection>());
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }
}
