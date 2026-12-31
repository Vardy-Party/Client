using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.LocalService.V1;
using VardyParty.LocalService.V2;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

/// <summary>
/// Shared domain registrations. Hosts still add auth, player, prefs store, and call
/// <see cref="VardyPartyHttpClientServiceCollectionExtensions.AddVardyPartyHttpClients"/>.
/// </summary>
public static class VardyPartyServiceCollectionExtensions
{
    public static IServiceCollection AddVardyParty(this IServiceCollection services)
    {
        services.AddV1TransportPlugin();
        services.AddV2TransportPlugin();
        services.AddSingleton<IPlaybackPlaylistProcessor, TransportPluginPlaylistProcessor>();

        services.AddSingleton<IGameMatcher, GameMatcher>();
        services.AddSingleton<IBbcJsonParser, BbcJsonParser>();
        services.AddSingleton<IBbcHtmlParser, BbcHtmlParser>();
        services.AddSingleton<IEnrichedGameService, EnrichedGameService>();
        services.AddSingleton<ILeagueFilterService, LeagueFilterService>();
        services.AddSingleton<IHomePagePresentationService, HomePagePresentationService>();
        services.AddSingleton<IStreamSwitchingService, StreamSwitchingService>();
        // Find-streams memory of which pages/hosts worked on this device (known working first).
        services.TryAddSingleton(sp => OutcomesForThisExit(sp.GetService<LocalServiceConnection>(), Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VardyParty",
            "stream-outcomes.tsv")));
        services.AddSingleton<IStreamSelectionCoordinator, StreamSelectionCoordinator>();
        // VAR-6 / CLI-RB-01: "VPN made this stream playable", from VPN-off history only.
        services.TryAddSingleton(sp => new StreamVpnRouteJudge(
            sp.GetService<StreamOutcomeHistory>(),
            sp.GetService<LocalServiceConnection>()));
        services.AddSingleton<WarmPlaybackUrlCache>();
        services.AddSingleton<ResolverRaceThrottle>();
        services.AddSingleton<IPlaybackStrainSink>(sp => sp.GetRequiredService<ResolverRaceThrottle>());
        services.AddSingleton<IUpcomingStreamPrewarmer>(sp =>
        {
            var prewarmer = ActivatorUtilities.CreateInstance<UpcomingStreamPrewarmer>(sp);
            PlaybackRecoverySignals.SameStreamRetryStarted += prewarmer.Kick;
            prewarmer.PlayingTokenReady += PlaybackRecoverySignals.RaisePlayingTokenReady;
            return prewarmer;
        });
        services.TryAddSingleton<ViewingActivity>();
        services.AddSingleton<StreamResolutionOrchestrator>();
        services.AddSingleton<IStreamResolutionOrchestrator>(sp => new ViewingAwareStreamResolutionOrchestrator(
            sp.GetRequiredService<StreamResolutionOrchestrator>(),
            sp.GetRequiredService<ViewingActivity>(),
            sp.GetService<LocalServiceConnection>()));
        services.AddSingleton<IStreamHealthReporter, StreamHealthReporter>();
        services.AddSingleton<ISessionIdProvider, SessionIdProvider>();
        services.AddSingleton<SelectionState>();
        services.AddSingleton<ILocalLanServiceAvailabilityMonitor, LocalLanServiceAvailabilityMonitor>();
        services.AddSingleton<AppForegroundRefresh>();
        services.AddSingleton<CatalogChangeFollower>();
        services.AddSingleton<IStreamResolver, StreamResolver>();
        // What the device was doing when a stream stalled. A host that builds a media engine
        // hands this to DelegatingMediaEngine as its observer. Off with
        // GamesApi:PlaybackDiagnostics=false, and while Information logging is off.
        services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PlaybackDiagnostics");
            var settings = sp.GetService<Microsoft.Extensions.Options.IOptions<GamesApiSettings>>();
            return new PlaybackDiagnosticsSampler(
                message => logger.LogInformation("{Message}", message),
                isEnabled: () => logger.IsEnabled(LogLevel.Information)
                    && (settings?.Value.PlaybackDiagnostics ?? true));
        });
        services.AddSingleton<IPlaylistReloadRecoveryStrategy>(sp =>
        {
            string? name = null;
            try
            {
                name = sp.GetService<Microsoft.Extensions.Options.IOptions<GamesApiSettings>>()?.Value.PlaylistReloadStrategy;
            }
            catch
            {
                // Hosts without a bound GamesApi section keep the default.
            }

            return PlaylistReloadStrategies.Resolve(name);
        });
        return services;
    }

    /// <summary>
    /// Client#456: recent verdicts are dropped when the exit changes. The first way out changes nothing when
    /// the app started with Use VPN on; after direct traffic it is a change like any other.
    /// </summary>
    internal static StreamOutcomeHistory OutcomesForThisExit(LocalServiceConnection? connection, string path)
    {
        var history = StreamOutcomeHistory.ForFile(path);
        if (connection is not null)
        {
            void Forget()
            {
                if (connection.ExitGeneration > 1 || (connection.ExitGeneration == 1 && connection.HasSentDirect))
                {
                    history.ForgetRecent();
                }
            }

            connection.ExitChanged += Forget;
            // The history may be first asked for after the exit has already changed.
            Forget();
        }

        return history;
    }
}
