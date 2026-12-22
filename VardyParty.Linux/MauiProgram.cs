using Avalonia.Controls.Maui;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Linux.Services;
using VardyParty.Hosting;
using VardyParty.HomeUi;
using VardyParty.Kernel;
using VardyParty.Presentation;

namespace VardyParty.Linux;

public static class MauiProgram
{
    // Held for the life of the process; the OS releases the lock when the process ends.
    private static LinuxSingleInstanceGuard? s_instanceGuard;

    public static MauiApp CreateMauiApp()
    {
        // Before anything of ours touches the shared config directory (Client#226): a second instance in the same
        // XDG config home is refused, because both would overwrite each other's VPN, pin and sign-in files.
        // Only the first call in a process takes the guard; a repeated call must not refuse its own process.
        if (s_instanceGuard is null)
        {
            var outcome = LinuxSingleInstanceGuard.TryAcquire(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VardyParty"),
                out s_instanceGuard,
                out var refusal);
            if (outcome == LinuxSingleInstanceOutcome.AlreadyRunning)
            {
                Console.Error.WriteLine(refusal);
                // A start from a launcher has no terminal to show that: add a desktop notification (best effort).
                LinuxRefusedStartNotice.TryShow(
                    !Console.IsErrorRedirected,
                    Environment.GetEnvironmentVariable("DISPLAY"),
                    Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
                Environment.Exit(LinuxSingleInstanceGuard.SecondInstanceExitCode);
            }
        }

        // Before any view exists: WSLg software raster cannot afford idle
        // animation clocks (see LinuxRenderPolicy).
        VardyParty.Presentation.HomeIdleAnimationPolicy.ReduceMotion =
            LinuxRenderPolicy.ReduceMotion(LinuxPlatformProbe.IsWsl, Environment.GetEnvironmentVariable);

        var builder = MauiApp.CreateBuilder();

        builder
            .UseMauiApp<App>()
            .UseAvaloniaApp();

#if EMBEDDED_LINUX_VIDEO
        // In-window compositing: VideoHostView is an Avalonia Image fed by
        // LibVLC software callbacks (see Controls/VideoHostViewHandler).
        // Compiled out (standalone libvlc window) with -p:EmbeddedLinuxVideo=false.
        builder.ConfigureMauiHandlers(handlers =>
            handlers.AddHandler<Controls.VideoHostView, Controls.VideoHostViewHandler>());
#endif

        var configuration = BuildConfiguration();
        builder.Configuration.AddConfiguration(configuration);

        builder.Services.Configure<Auth0Settings>(configuration.GetSection(Auth0Settings.SectionName));
        builder.Services.Configure<APISettings>(configuration.GetSection(APISettings.SectionName));
        builder.Services.Configure<GamesApiSettings>(configuration.GetSection(GamesApiSettings.SectionName));
        builder.Services.Configure<StreamHealthSettings>(configuration.GetSection(StreamHealthSettings.SectionName));
        builder.Services.Configure<BbcFixturesSettings>(configuration.GetSection(BbcFixturesSettings.SectionName));

        builder.Logging.AddConsole();
        builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VardyParty",
            "logs")));
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);

        builder.Services.AddSingleton<ILeagueFilterPreferencesStore, InMemoryLeagueFilterPreferencesStore>();
        builder.Services.AddVardyParty();

        // Real Auth0 session (device-code flow with QR, encrypted token cache),
        // ported from the retired VardyParty.Linux head.
        builder.Services.AddSingleton<LinuxAuthService>();
        builder.Services.AddSingleton<IAuthTokenProvider>(sp => sp.GetRequiredService<LinuxAuthService>());
        builder.Services.AddSingleton<IAuthLoginService>(sp => sp.GetRequiredService<LinuxAuthService>());

        var apiSettings = configuration.GetSection(APISettings.SectionName).Get<APISettings>();
        // AppData folder matches FileDesktopPendingUpdateStore / LinuxAuthService
        // ("VardyParty"), not the retired VardyParty.Desktop head name.
        builder.Services.AddSingleton<VardyParty.Ports.IDnsPreferencesStore>(_ =>
            new VardyParty.Ports.FileDnsPreferencesStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "dns-preferences.json")));
        builder.Services.AddSingleton<VardyParty.Ports.IStreamHealthDataCollectionPreferencesStore>(_ =>
            new VardyParty.Ports.FileStreamHealthDataCollectionPreferencesStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "stream-health-data-collection.json")));
        builder.Services.AddSingleton<VardyParty.Ports.IStreamHealthClientEnvironment>(sp =>
            new VardyParty.Ports.RuntimeStreamHealthClientEnvironment(
                localServiceVersion: () => sp.GetService<VardyParty.Streaming.ILocalLanPlayService>()?.DiscoveredServiceVersion));
        builder.Services.AddSingleton<VardyParty.Ports.IRemoteComputePreferences>(_ =>
            new VardyParty.Ports.FileRemoteComputePreferences(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "remote-compute.json")));
        builder.Services.AddSingleton<VardyParty.Hosting.IVpnProfileStore>(_ =>
            new VardyParty.Hosting.FileVpnProfileStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "vpn-profile.conf")));
        builder.Services.AddSingleton<VardyParty.Ports.IVpnUsePreferencesStore>(_ =>
            new VardyParty.Ports.FileVpnUsePreferencesStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "vpn-use-preferences.json")));
        builder.Services.AddSingleton<VardyParty.Ports.ILocalServiceTrustStore>(_ =>
            new VardyParty.Ports.FileLocalServiceTrustStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VardyParty",
                "local-service-pin.json")));
        builder.Services.AddVardyPartyHttpClients(apiSettings?.IgnoreSslCertificateErrors ?? false);
        // Linux desktop: supplies the exit, may prompt for a profile, not focus-keyed.
        builder.Services.AddVpnPlatform(() => VardyParty.Hosting.VpnPlatformProfile.Linux);

        builder.Services.AddSingleton<IHomeAssetLocator, LinuxHomeAssetLocator>();

        // LibVLC playback in a dedicated native window (lazy init; see
        // LinuxVideoPlayerService for the Avalonia-12 surface rationale).
        builder.Services.AddSingleton<VardyParty.Playback.INativeVideoPlayerService, LinuxVideoPlayerService>();

        // UI sounds: registered per composition root (not in AddVardyParty).
        // Must precede AddVardyPartyHomeUi so its Null/in-memory TryAdd
        // fallbacks defer to these. Initialised after first render.
        // VARDYPARTY_NO_SOUND=1 (or the no-sound flag file) swaps in the null
        // player for crash bisecting.
        builder.Services.AddSingleton<VardyParty.Ports.ISoundPreferencesStore, FileSoundPreferencesStore>();
        if (VardyParty.Ports.UiSoundKillSwitch.IsDisabled)
        {
            Console.WriteLine($"[MauiProgram] UI sounds disabled via {VardyParty.Ports.UiSoundKillSwitch.Trigger} (NullUiSoundPlayer)");
            builder.Services.AddSingleton<VardyParty.Ports.IUiSoundPlayer, VardyParty.Ports.NullUiSoundPlayer>();
        }
        else
        {
            builder.Services.AddSingleton<VardyParty.Ports.IUiSoundPlayer, SoundFlowUiSoundPlayer>();
        }

        // No MAUI file picker on Linux: choose a file or paste the profile. Before AddVardyPartyHomeUi (its TryAdd is the fallback).
        builder.Services.AddSingleton<VardyParty.Ports.IVpnProfileInput, VardyParty.Linux.Services.LinuxVpnProfileInput>();
        builder.Services.AddVardyPartyHomeUi();
        if (LinuxSnapSideload.IsVardyPartySnap())
        {
            builder.Services.AddSingleton<IRunningAppVersion>(_ =>
                new AssemblyRunningAppVersion(typeof(MauiProgram).Assembly));
            builder.Services.AddSingleton<IDesktopPendingUpdateStore, FileDesktopPendingUpdateStore>();
            builder.Services.AddSingleton<IDesktopPackageApplier, LinuxSnapSideloadApplier>();
            builder.Services.AddSingleton<IDesktopUpdateService, GitHubDesktopUpdateService>();
            builder.Services.AddSingleton<ILocalServicePackageApplier, LocalServiceSnapApplier>();
            builder.Services.AddSingleton<ILocalServiceUpdateService, LocalServiceUpdateService>();
        }
        builder.Services.AddSingleton<Pages.LinuxHomePage>();

        return builder.Build();
    }

    private static IConfiguration BuildConfiguration()
    {
        var configurationBuilder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddEnvironmentVariables();

        // Point the head at another API deployment without editing appsettings:
        // VARDYPARTY_LINUX_API=local|preview|production
        var target = Environment.GetEnvironmentVariable("VARDYPARTY_LINUX_API")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(target))
        {
            var baseConfig = configurationBuilder.Build();
            var overrideUrl = target switch
            {
                "local" => baseConfig["Api:HeadlessBaseUrl-Local"],
                "preview" => baseConfig["Api:HeadlessBaseUrl-Preview"],
                _ => baseConfig["Api:HeadlessBaseUrl"],
            };
            if (!string.IsNullOrWhiteSpace(overrideUrl))
            {
                configurationBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Api:HeadlessBaseUrl"] = overrideUrl,
                });
            }
        }

        return configurationBuilder.Build();
    }
}
