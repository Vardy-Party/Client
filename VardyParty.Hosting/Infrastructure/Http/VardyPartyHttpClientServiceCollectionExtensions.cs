using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

/// <summary>
/// Typed HttpClients. Internet calls share <see cref="DualStackSocketsHttpHandler"/>;
/// LAN discovery keeps the platform default handler.
/// </summary>
public static class VardyPartyHttpClientServiceCollectionExtensions
{
    public static IServiceCollection AddVardyPartyHttpClients(
        this IServiceCollection services,
        bool ignoreSslCertificateErrors = false)
    {
        services.AddTransient<Auth0ApiTokenHandler>();
        services.AddTransient<M3U8HttpHandler>();

        services.TryAddSingleton<LocalServiceConnection>();
        services.TryAddSingleton<ILocalServiceTrustStore, InMemoryLocalServiceTrustStore>();
        services.TryAddSingleton<ILocalServiceTrust>(sp => new LocalServiceTrust(sp.GetRequiredService<ILocalServiceTrustStore>()));
        services.TryAddSingleton<IDnsPreferencesStore, InMemoryDnsPreferencesStore>();
        services.TryAddSingleton<IStreamHealthDataCollectionPreferencesStore, InMemoryStreamHealthDataCollectionPreferencesStore>();
        services.TryAddSingleton<IStreamHealthClientEnvironment, NullStreamHealthClientEnvironment>();
        services.TryAddSingleton<IRemoteComputePreferences, InMemoryRemoteComputePreferences>();
        services.TryAddSingleton<IRemoteComputeKeepAlive, NoopRemoteComputeKeepAlive>();
        services.AddSingleton<IRemoteComputePlay, RemoteComputePlayClient>();
        // Talks to the API and to LocalService: the LAN pin applies to LAN address literals only.
        services.AddHttpClient<IRemoteComputeController, RemoteComputeController>()
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => LocalServiceHttp.Guard(
                sp.GetRequiredService<ILocalServiceTrust>(),
                FirstPartyApiRoutingHandler.Create(
                    sp,
                    ignoreSslCertificateErrors,
                    localServiceTrust: sp.GetRequiredService<ILocalServiceTrust>())));
        services.AddHttpClient(VpnHttpDirectory.HttpName)
            .ConfigurePrimaryHttpMessageHandler(sp => LocalServiceHttp.CreateHandler(sp.GetRequiredService<ILocalServiceTrust>()))
            .ConfigureHttpClient(client => client.Timeout = VpnHttpDirectory.RequestTimeout);
        services.TryAddSingleton<VpnClientTransport>();
        services.TryAddSingleton<IVpnClientTransport>(sp => sp.GetRequiredService<VpnClientTransport>());
        services.TryAddSingleton<IVpnClientRoute>(sp => sp.GetRequiredService<VpnClientTransport>());
        services.TryAddSingleton<IVpnProfileStore, InMemoryVpnProfileStore>();
        services.TryAddSingleton<IVpnUsePreferencesStore, InMemoryVpnUsePreferencesStore>();
        services.TryAddSingleton<IVpnSupplyGate>(_ => new FixedVpnSupplyGate(true));
        services.TryAddSingleton<IVpnRouteTable, UdpRouteTable>();
        services.TryAddSingleton<IVpnLanInterfaces, SystemLanInterfaces>();
        services.TryAddSingleton<IVpnLanAddress, RoutedLanAddress>();
        services.TryAddSingleton<IVpnDirectory, VpnHttpDirectory>();
        services.TryAddSingleton<IVpnProxyAuthenticator, LocalServiceVpnProxyAuthenticator>();
        services.AddHttpClient(LocalServiceVpnProxyAuthenticator.HttpName)
            .ConfigurePrimaryHttpMessageHandler(sp => LocalServiceHttp.CreateHandler(sp.GetRequiredService<ILocalServiceTrust>()))
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(5));
        services.TryAddSingleton<IVpnExitHost, LanVpnExitHost>();
        services.TryAddSingleton<IVpnCarrierHost, VpnTunnelCarrier>();
        services.TryAddSingleton<IVpnTunnelProgram, WireProxyHost>();
        services.TryAddSingleton<IVpnCoordinator, VpnCoordinator>();
        services.TryAddSingleton<IGeoLocationProbe, GeoLocationProbe>();
        services.AddHttpClient(GeoLocationProbe.HttpName)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp))
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(5));
        services.TryAddSingleton<VpnExitDescriber>();
        services.TryAddSingleton<IVpnExitDescriber>(sp => sp.GetRequiredService<VpnExitDescriber>());
        services.TryAddSingleton<IVpnRelayList>(sp => sp.GetRequiredService<VpnExitDescriber>());
        // Client#457: the public relay list, needed before the first tunnel is up: through the VPN while a
        // verified exit exists, direct otherwise (owner decision 30 Dec 2026). It carries no token.
        services.AddHttpClient(VpnExitDescriber.HttpName)
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, requiresToken: false))
            .ConfigureHttpClient(client => client.Timeout = VpnExitDescriber.FetchTimeout);
        // Client#424: the best VPN server, applied to this device's own tunnel.
        services.TryAddSingleton<ViewingActivity>();
        // Client#455: the change versions the app has used, shared by the games and the VPN server followers.
        services.TryAddSingleton<ChangeVersions>();
        services.TryAddSingleton<IBestVpnServerApi, BestVpnServerApi>();
        services.TryAddSingleton<VpnServerMemory>();
        // The coordinator asks this at start; the relay list and library are resolved only then (no cycle).
        services.TryAddSingleton<IVpnStartServer>(sp => new VpnStartServer(
            sp.GetRequiredService<IBestVpnServerApi>(),
            () => sp.GetRequiredService<IVpnRelayList>(),
            sp.GetRequiredService<IVpnUsePreferencesStore>(),
            sp.GetRequiredService<ViewingActivity>(),
            sp.GetRequiredService<VpnServerMemory>(),
            sp.GetRequiredService<ChangeVersions>(),
            sp.GetRequiredService<ILogger<VpnStartServer>>(),
            () => sp.GetService<IVpnProfileLibrary>()));
        services.TryAddSingleton<IVpnServerChoice>(sp => new VpnServerFollower(
            sp.GetRequiredService<IBestVpnServerApi>(),
            sp.GetRequiredService<IVpnRelayList>(),
            sp.GetService<IVpnCoordinator>() as IVpnServerSwitch,
            sp.GetRequiredService<IVpnProfileStore>(),
            sp.GetRequiredService<IVpnUsePreferencesStore>(),
            sp.GetRequiredService<ViewingActivity>(),
            sp.GetRequiredService<ILogger<VpnServerFollower>>(),
            sp.GetService<IVpnProfileLibrary>(),
            versions: sp.GetRequiredService<ChangeVersions>(),
            tries: sp.GetRequiredService<VpnServerMemory>()));
        services.AddHttpClient(BestVpnServerApi.HttpName)
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors))
            .ConfigureHttpClient((sp, client) =>
            {
                var baseUrl = sp.GetRequiredService<IOptions<APISettings>>().Value.HeadlessBaseUrl
                    ?.Trim()
                    .TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    client.BaseAddress = new Uri(baseUrl + "/");
                }

                client.Timeout = TimeSpan.FromSeconds(20);
            });
        services.TryAddSingleton<IDnsOverHttpsEndpoint, CloudflareDnsOverHttpsEndpoint>();
        services.AddSingleton<CloudflareDnsOverHttpsClient>();
        services.AddSingleton<IDnsOverHttpsClient>(sp => sp.GetRequiredService<CloudflareDnsOverHttpsClient>());
        services.AddSingleton<IHostNameResolver, SystemThenDohHostNameResolver>();

        HttpMessageHandler CreateHandler(
            IServiceProvider sp,
            bool ignoreSsl = false,
            bool useCookies = true,
            ILocalServiceTrust? localServiceTrust = null,
            System.Net.CookieContainer? cookieContainer = null) =>
            DualStackSocketsHttpHandler.CreateSwitchable(
                ignoreSslCertificateErrors: ignoreSsl,
                useCookies: useCookies,
                hostNameResolver: sp.GetRequiredService<IHostNameResolver>(),
                vpnTransport: sp.GetRequiredService<IVpnClientTransport>(),
                localServiceTrust: localServiceTrust,
                cookieContainer: cookieContainer,
                connectLogger: sp.GetService<ILoggerFactory>()?.CreateLogger("VardyParty.Connect"));

        // Refuses, rather than sends direct, while the viewer wants VPN and no route is installed (Client#210).
        static VpnWantedGuardHandler Guard(IServiceProvider sp) => new(
            () => sp.GetService<IVpnCoordinator>(),
            sp.GetRequiredService<IVpnClientTransport>());

        // First-party API-host clients (Auth0 sign-in, games API, stream-health reports, remote
        // compute, LocalService update catalogue) all take FirstPartyApiRoutingHandler.Create: through
        // the VPN when it is verified up and the request has a token, direct otherwise, never the
        // fail-closed dialer. The BBC fixtures client below is the one token-less client on the policy
        // (requiresToken: false, Client#232). Stream, probe and playback clients keep CreateHandler (fail-closed).
        services.AddHttpClient(Auth0HttpClients.Name)
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, issuesTokens: true));

        services.AddHttpClient(PlaybackHttpClients.Probe)
            .AddHttpMessageHandler(Guard)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp))
            .ConfigureHttpClient(client => client.Timeout = PlaybackHttpClients.ProbeTimeout);

        // LocalLanPlayService is a typed (transient) client: every consumer shares one /mp lane.
        services.TryAddSingleton<V2HarvestHub>();
        services.AddHttpClient<ILocalLanPlayService, LocalLanPlayService>(LocalLanPlayHttpClient.Name)
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => LocalServiceHttp.CreateHandler(sp.GetRequiredService<ILocalServiceTrust>()))
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(3));
        services.AddSingleton<ILocalLanDnsNotifier, LocalLanDnsNotifier>();
        services.TryAddSingleton<ILocalServiceRediscovery, LocalServiceRediscovery>();

        // BBC scores are public metadata with no streaming-site IP-block reason to need the VPN and no token to carry:
        // through the VPN while a verified exit exists, over the ordinary gateway while there is none (never blocked by
        // the fail-closed dialer). Client#232; see docs/VPN_PLAN.md.
        services.AddHttpClient<IBbcFixturesService, BbcFixturesService>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, requiresToken: false));

        services.AddHttpClient<IStreamHealthService, StreamHealthService>()
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors));

        services.AddHttpClient<ApiService>()
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors))
            .ConfigureHttpClient(client =>
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation(
                    VardyPartyClientApiVersion.HeaderName,
                    VardyPartyClientApiVersion.DefaultHeaderValue);
            });
        services.AddTransient<IApiService>(sp => sp.GetRequiredService<ApiService>());
        services.AddTransient<IGamesCatalogApi>(sp => sp.GetRequiredService<ApiService>());
        services.AddTransient<ResolveFreshPlaybackUrlAsync>(sp =>
            PlaybackUrlResolver.Bind(
                sp.GetRequiredService<IApiService>(),
                sp.GetService<WarmPlaybackUrlCache>(),
                raceThrottle: sp.GetService<ResolverRaceThrottle>()));
        services.AddTransient<IAuth0OAuthClient, Auth0OAuthClient>();

        services.AddHttpClient<IStreamHealthChecker, StreamHealthChecker>()
            .AddHttpMessageHandler(Guard)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp));

        services.AddHttpClient<IRacePlaylistProbe, RacePlaylistProbe>()
            .AddHttpMessageHandler(Guard)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp))
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(5));

        // Option 2 switch-back playlist probe: one shared implementation for every platform.
        services.AddHttpClient<HttpSwitchBackProbe>(nameof(ISwitchBackProbe))
            .AddHttpMessageHandler(Guard)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp))
            .ConfigureHttpClient(client => client.Timeout = HttpSwitchBackProbe.Timeout);

        // Client#493: after an exit change the watched row is given a new link before it is probed.
        services.AddTransient<ISwitchBackProbe>(sp =>
        {
            var probe = sp.GetRequiredService<HttpSwitchBackProbe>();
            return sp.GetService<IStreamSwitchingService>() is { } switching
                // No race hold and no warm take: this link is not about to be attached, so finding does not yield to it.
                ? new ExitAwareSwitchBackProbe(probe, switching, PlaybackUrlResolver.Bind(sp.GetRequiredService<IApiService>()))
                : probe;
        });

        // Named client for Android ExoPlayer / managed media fetches (DoH-aware).
        // Timeout is infinite so Media3 Open/Close own stall detection.
        // Its cookies are shared (one jar, every handler rotation): Windows copies a playlist
        // host's session cookie into AdaptiveMediaSource, which fetches variants itself.
        services.TryAddSingleton<PlaybackCookieJar>();
        services.AddHttpClient(PlaybackHttpClients.Media)
            .AddHttpMessageHandler(Guard)
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(
                sp,
                cookieContainer: sp.GetRequiredService<PlaybackCookieJar>().Container))
            .ConfigureHttpClient(client => client.Timeout = PlaybackHttpClients.MediaTimeout);

        services.AddHttpClient("StreamApi")
            .AddHttpMessageHandler(Guard)
            .AddHttpMessageHandler<M3U8HttpHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp, useCookies: true));

        services.AddHttpClient(GitHubDesktopUpdateService.HttpClientName, client =>
            {
                client.BaseAddress = new Uri("https://api.github.com/");
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "VardyParty-Client");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                client.Timeout = TimeSpan.FromSeconds(20);
            })
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp));

        services.AddHttpClient(GitHubDesktopUpdateService.AssetHttpClientName, client =>
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "VardyParty-Client");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/octet-stream");
                client.Timeout = TimeSpan.FromMinutes(15);
            })
            .ConfigurePrimaryHttpMessageHandler(sp => CreateHandler(sp));

        services.AddPresence(ignoreSslCertificateErrors);

        services.TryAddSingleton<ILocalServicePackageApplier, NullLocalServicePackageApplier>();
        services.TryAddSingleton<ILocalServiceUpdateService, NullLocalServiceUpdateService>();

        services.AddHttpClient(LocalServiceUpdateService.HttpClientName)
            .AddHttpMessageHandler<Auth0ApiTokenHandler>()
            .ConfigurePrimaryHttpMessageHandler(sp => FirstPartyApiRoutingHandler.Create(sp, ignoreSslCertificateErrors))
            .ConfigureHttpClient((sp, client) =>
            {
                var baseUrl = sp.GetRequiredService<IOptions<APISettings>>().Value.HeadlessBaseUrl
                    ?.Trim()
                    .TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    client.BaseAddress = new Uri(baseUrl + "/");
                }

                client.Timeout = TimeSpan.FromMinutes(15);
            });

        return services;
    }
}
