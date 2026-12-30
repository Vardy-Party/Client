using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using VardyParty.TestSupport;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Hosting;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// First-party API-host clients use <see cref="FirstPartyApiRoutingHandler"/>: through the VPN
/// when it is verified up and the request has a token, direct otherwise, and never blocked by
/// the fail-closed dialer. The token-less exception (sign-in, token refresh) avoids the circular
/// refresh that showed "Can't reach the games service while VPN is on". Stream, candidate,
/// playback and probe clients stay fail-closed.
/// </summary>
public class FirstPartyHttpClientsRoutingTests
{
    /// <summary>Every client that calls the first-party API host (or signs in to it). Add new ones here.</summary>
    public static TheoryData<string> FirstPartyApiClients => new()
    {
        Auth0HttpClients.Name,
        typeof(ApiService).Name,
        typeof(IStreamHealthService).Name,
        typeof(IRemoteComputeController).Name,
        LocalServiceUpdateService.HttpClientName,
        typeof(INicknameService).Name,
        BestVpnServerApi.HttpName,
    };

    /// <summary>Token-less public metadata clients: VPN while a verified exit exists, direct otherwise.</summary>
    public static TheoryData<string> TokenlessMetadataClients => new()
    {
        typeof(IBbcFixturesService).Name,
        // Client#457: the provider's public relay list, needed before the first tunnel is up.
        VpnExitDescriber.HttpName,
    };

    public static TheoryData<string> FailClosedStreamClients => new()
    {
        PlaybackHttpClients.Probe,
        PlaybackHttpClients.Media,
        "StreamApi",
        typeof(IStreamHealthChecker).Name,
        typeof(IRacePlaylistProbe).Name,
        typeof(ISwitchBackProbe).Name,
    };

    [Theory]
    [MemberData(nameof(FirstPartyApiClients))]
    public void FirstPartyApiClient_UsesTheFirstPartyRoutingPolicy(string clientName)
    {
        // Arrange
        var factory = CreateHandlerFactory(out _);

        // Act
        var chain = Chain(factory.CreateHandler(clientName));

        // Assert
        Assert.Contains(chain, handler => handler is FirstPartyApiRoutingHandler);
    }

    [Fact]
    public void EveryClientWithTheAuth0TokenHandler_UsesThePolicyOrIsAnExplicitLanClient()
    {
        // Arrange
        var factory = CreateHandlerFactory(out var services);
        var lanClients = new HashSet<string> { LocalLanPlayHttpClient.Name, typeof(ILocalLanPlayService).Name };
        var names = services
            .Where(d => d.ServiceType == typeof(IConfigureOptions<HttpClientFactoryOptions>))
            .Select(d => d.ImplementationInstance)
            .OfType<ConfigureNamedOptions<HttpClientFactoryOptions>>()
            .Select(o => o.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct()
            .ToList();

        // Act
        var forgotten = names
            .Select(name => (name, chain: Chain(factory.CreateHandler(name!))))
            .Where(c => c.chain.Any(h => h is Auth0ApiTokenHandler))
            .Where(c => !c.chain.Any(h => h is FirstPartyApiRoutingHandler))
            .Select(c => c.name!)
            .Where(name => !lanClients.Contains(name))
            .ToList();

        // Assert
        Assert.NotEmpty(names);
        Assert.Empty(forgotten);
    }

    [Theory]
    [MemberData(nameof(FailClosedStreamClients))]
    public void StreamAndProbeClient_StillUsesTheFailClosedVpnHandler(string clientName)
    {
        // Arrange
        var factory = CreateHandlerFactory(out _);

        // Act
        var chain = Chain(factory.CreateHandler(clientName));

        // Assert
        Assert.Contains(chain, handler => handler is VpnSwitchableHttpMessageHandler);
        Assert.DoesNotContain(chain, handler => handler is FirstPartyApiRoutingHandler);
    }

    /// <summary>The LAN local-service link never takes the VPN dialer, fail-closed or not (Client#454).</summary>
    [Theory]
    [InlineData(LocalLanPlayHttpClient.Name)]
    [InlineData("VpnHttpDirectory")]
    [InlineData("LocalServiceVpnProxyAuthenticator")]
    public void LanLocalServiceClient_NeverUsesTheVpnDialer(string client)
    {
        // Arrange
        var factory = CreateHandlerFactory(out _);
        var name = client switch
        {
            "VpnHttpDirectory" => VpnHttpDirectory.HttpName,
            "LocalServiceVpnProxyAuthenticator" => LocalServiceVpnProxyAuthenticator.HttpName,
            _ => client
        };

        // Act
        var chain = Chain(factory.CreateHandler(name));

        // Assert
        Assert.DoesNotContain(chain, handler => handler is VpnSwitchableHttpMessageHandler);
        Assert.DoesNotContain(chain, handler => handler is FirstPartyApiRoutingHandler);
    }

    [Fact]
    public async Task Send_WhenTheVpnIsConnectedAndTheRequestHasAToken_GoesThroughTheVpnDialer()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("sentinel dial"));
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true);
        using var http = new HttpClient(sut);

        // Act
        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(Request(token: "token")));

        // Assert
        dialer.Verify(d => d.DialAsync("api.example.test", 443, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, direct.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WhenTheVpnIsOffNotConnectedOrReconnecting_GoesDirectAndIsNotBlocked(bool failClosedInstalled)
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        var direct = new RecordingHandler();
        using var sut = CreateHandler(
            failClosedInstalled ? FailClosedDialer.Instance : dialer.Object,
            direct,
            vpnUp: () => false);
        using var http = new HttpClient(sut);

        // Act
        using var response = await http.SendAsync(Request(token: "token"));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Send_WhenTheVpnIsUpButTheRequestHasNoToken_GoesDirect()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true);
        using var http = new HttpClient(sut);

        // Act (the token refresh request carries no bearer)
        using var response = await http.SendAsync(Request(token: null));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Send_WhenTheClientIssuesTokens_GoesDirectEvenWithABearerAndTheVpnUp()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true, issuesTokens: true);
        using var http = new HttpClient(sut);

        // Act
        using var response = await http.SendAsync(Request(token: "expired"));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Send_DecidesPerRequest_WhenTheVpnComesUpAndGoesDown()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("sentinel dial"));
        var direct = new RecordingHandler();
        var up = false;
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => up);
        using var http = new HttpClient(sut);

        // Act
        using var first = await http.SendAsync(Request(token: "token"));
        up = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(Request(token: "token")));
        up = false;
        using var third = await http.SendAsync(Request(token: "token"));

        // Assert
        Assert.Equal(2, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [MemberData(nameof(TokenlessMetadataClients))]
    public void TokenlessMetadataClient_UsesThePolicyAndNotTheFailClosedHandler(string clientName)
    {
        // Arrange
        var factory = CreateHandlerFactory(out _);

        // Act
        var chain = Chain(factory.CreateHandler(clientName));

        // Assert
        Assert.Contains(chain, handler => handler is FirstPartyApiRoutingHandler);
        Assert.DoesNotContain(chain, handler => handler is VpnSwitchableHttpMessageHandler);
    }

    [Theory]
    [MemberData(nameof(TokenlessMetadataClients))]
    public void TokenlessMetadataClient_WithNoVerifiedExit_SendsATokenlessRequestDirect(string clientName)
    {
        // Arrange
        var factory = CreateHandlerFactory(out _);
        var policy = Chain(factory.CreateHandler(clientName)).OfType<FirstPartyApiRoutingHandler>().Single();

        // Act
        var viaVpn = policy.UsesVpn(Request(token: null));

        // Assert (the VPN is off in this container: no verified exit)
        Assert.False(viaVpn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_BusinessRule_TokenlessMetadataWithNoVerifiedExit_GoesDirectAndNeverDials(bool failClosedInstalled)
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        var direct = new RecordingHandler();
        using var sut = CreateHandler(
            failClosedInstalled ? FailClosedDialer.Instance : dialer.Object,
            direct,
            vpnUp: () => false,
            requiresToken: false);
        using var http = new HttpClient(sut);

        // Act
        using var response = await http.SendAsync(Request(token: null));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Send_BusinessRule_TokenlessMetadataWithAVerifiedExit_NeverGoesDirect()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var sentinel = new IOException("sentinel dial");
        var dialer = fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(sentinel);
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true, requiresToken: false);
        using var http = new HttpClient(sut);

        // Act
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(Request(token: null)));

        // Assert
        Assert.Same(sentinel, failure.InnerException);
        Assert.Equal(0, direct.Sent);
        dialer.Verify(d => d.DialAsync("api.example.test", 443, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Send_WhenARequiresTokenFalseClientHasTheVpnUp_GoesThroughTheVpnWithoutABearer()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("sentinel dial"));
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true, requiresToken: false);
        using var http = new HttpClient(sut);

        // Act
        await Assert.ThrowsAsync<HttpRequestException>(() => http.SendAsync(Request(token: null)));

        // Assert
        dialer.Verify(d => d.DialAsync("api.example.test", 443, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, direct.Sent);
    }

    [Fact]
    public async Task Send_WhenATokenIssuingClientIsNotTokenRequired_StillGoesDirect()
    {
        // Arrange
        var fixture = AutoMoqFixture.Create();
        var dialer = fixture.GetMock<IVpnDialer>();
        var direct = new RecordingHandler();
        using var sut = CreateHandler(dialer.Object, direct, vpnUp: () => true, issuesTokens: true, requiresToken: false);
        using var http = new HttpClient(sut);

        // Act
        using var response = await http.SendAsync(Request(token: null));

        // Assert
        Assert.Equal(1, direct.Sent);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static FirstPartyApiRoutingHandler CreateHandler(
        IVpnDialer dialer,
        HttpMessageHandler direct,
        Func<bool> vpnUp,
        bool issuesTokens = false,
        bool requiresToken = true)
    {
        var transport = new VpnClientTransport();
        transport.Use(dialer);
        return new FirstPartyApiRoutingHandler(
            DualStackSocketsHttpHandler.CreateSwitchable(vpnTransport: transport),
            direct,
            vpnUp,
            issuesTokens,
            requiresToken);
    }

    private static HttpRequestMessage Request(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.test/games");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static IHttpMessageHandlerFactory CreateHandlerFactory(out IServiceCollection services)
    {
        services = new ServiceCollection();
        services.AddVardyPartyHttpClients();
        // The API clients sit behind the token handler; its token source is not under test.
        services.AddSingleton(AutoMoqFixture.Create().GetMock<IAuthTokenProvider>().Object);
        return services.BuildServiceProvider().GetRequiredService<IHttpMessageHandlerFactory>();
    }

    private static List<HttpMessageHandler> Chain(HttpMessageHandler handler)
    {
        var chain = new List<HttpMessageHandler>();
        for (var current = handler; current is not null;)
        {
            chain.Add(current);
            current = (current as DelegatingHandler)?.InnerHandler;
        }

        return chain;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
