using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using AutoFixture;
using Xunit;
using VardyParty.TestSupport;
using VardyParty.Auth;
using VardyParty.Hosting;
using VardyParty.Playback;
using VardyParty.Streaming;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The games API and the Auth0 sign-in are first-party calls. They must never be sent through
/// the VPN transport: a token refresh that has to cross the exit proxy needs the very token
/// it is trying to refresh, and the games board then reads "Can't reach the games service".
/// </summary>
public class FirstPartyHttpClientsBypassVpnTests
{
    [Fact]
    public void Auth0Client_DoesNotUseTheVpnTransport()
    {
        // Arrange
        var factory = CreateHandlerFactory();

        // Act
        var usesVpn = ChainContainsVpnHandler(factory.CreateHandler(Auth0HttpClients.Name));

        // Assert
        Assert.False(usesVpn);
    }

    [Fact]
    public void GamesApiClient_DoesNotUseTheVpnTransport()
    {
        // Arrange
        var factory = CreateHandlerFactory();

        // Act
        var usesVpn = ChainContainsVpnHandler(factory.CreateHandler(typeof(ApiService).Name));

        // Assert
        Assert.False(usesVpn);
    }

    [Fact]
    public void PlaybackProbeClient_StillUsesTheVpnTransport()
    {
        // Arrange
        var factory = CreateHandlerFactory();

        // Act
        var usesVpn = ChainContainsVpnHandler(factory.CreateHandler(PlaybackHttpClients.Probe));

        // Assert
        Assert.True(usesVpn);
    }

    private static IHttpMessageHandlerFactory CreateHandlerFactory()
    {
        var services = new ServiceCollection();
        services.AddVardyPartyHttpClients();
        // The games API client sits behind the token handler; its token source is not under test.
        services.AddSingleton(AutoMoqFixture.Create().GetMock<IAuthTokenProvider>().Object);
        return services.BuildServiceProvider().GetRequiredService<IHttpMessageHandlerFactory>();
    }

    private static bool ChainContainsVpnHandler(HttpMessageHandler handler)
    {
        for (var current = handler; current is not null;)
        {
            if (current is VpnSwitchableHttpMessageHandler)
            {
                return true;
            }

            current = (current as DelegatingHandler)?.InnerHandler;
        }

        return false;
    }
}
