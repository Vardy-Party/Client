using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client-to-LocalService VPN rule: while Use VPN is off on this device its play calls carry
/// X-Vardy-Vpn: 0 (LocalService serves them direct); while VPN is wanted the header is absent
/// (LocalService fails closed when the exit is down).
/// </summary>
public class LocalServiceVpnHeaderTests
{
    private const string Endpoint = "http://10.0.0.4:5070";

    [Theory]
    [Trait("Protocol", "CLI-OFF-01")]
    [InlineData(false, "0")]
    [InlineData(true, null)]
    public async Task Play_CarriesTheVpnOffFlagOnlyWhileVpnIsOff(bool wantsVpn, string? expected)
    {
        // Arrange
        HttpRequestMessage? play = null;
        var connection = new LocalServiceConnection { WantsVpn = wantsVpn };
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler(request =>
            {
                if (request.RequestUri?.AbsolutePath.Contains("/play/", StringComparison.Ordinal) == true)
                    play = request;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"url":"https://cdn.example.test/live.m3u8"}""", Encoding.UTF8, "application/json")
                };
            })),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            connection: connection);
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        service.SetCapabilitiesForTests("play.stream");

        // Act
        await service.ResolveM3U8UrlAsync("https://streams.example.test/match");

        // Assert
        Assert.NotNull(play);
        Assert.Equal(connection.Id, Assert.Single(play!.Headers.GetValues(LocalServiceConnection.HeaderName)));
        if (expected is null)
            Assert.False(play.Headers.Contains(LocalServiceConnection.VpnHeaderName));
        else
            Assert.Equal(expected, Assert.Single(play.Headers.GetValues(LocalServiceConnection.VpnHeaderName)));
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(next(request));
    }
}
