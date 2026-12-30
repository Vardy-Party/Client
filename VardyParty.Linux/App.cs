using VardyParty.HomeUi;
using VardyParty.Streaming;

namespace VardyParty.Linux;

public class App : Application
{
    private readonly IServiceProvider _services;

    public App(IServiceProvider services)
    {
        _services = services;
        UserAppTheme = AppTheme.Dark;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Auth, games feed, stream resolution and playback are all wired
        // inside LinuxHomePage (mirrors HomeHostPage on the MAUI head).
        var page = _services.GetRequiredService<Pages.LinuxHomePage>();

        // LAN local-service availability monitoring runs for the app lifetime.
        _services.GetService<ILocalLanServiceAvailabilityMonitor>()?.Start();

        // Start the VPN watcher once for the process (not from a view model
        // constructor). Start is idempotent, so a second window is harmless.
        _services.GetService<VardyParty.Ports.IVpnCoordinator>()?.Start();
        _services.GetService<VardyParty.Ports.IVpnServerChoice>()?.Start();

        var window = new Window(page)
        {
            Title = "Vardy Party",
            Width = 1280,
            Height = 800,
        };
        WireForegroundState(window);
        // First, so sound stops before the VPN release makes the closing window wait (Client#300).
        var player = _services.GetService<VardyParty.Playback.INativeVideoPlayerService>() as Services.LinuxVideoPlayerService;
        window.StopPlaybackOnClose(() => player?.StopPlayback());
        window.ReleaseVpnOnClose(_services.GetService<VardyParty.Ports.IVpnCoordinator>());
        return window;
    }

    /// <summary>
    /// Match-event notifications follow the window lifecycle (same mapping
    /// as the MAUI head's App): visible = foregrounded; Stopped/minimized
    /// delivers nothing; Deactivated (e.g. the native VLC window taking
    /// focus during playback) keeps notifications flowing so the
    /// "playing → toast only" policy row still delivers. If the Avalonia
    /// preview backend never raises Stopped, the state simply stays
    /// foregrounded — the pre-feature behaviour.
    /// </summary>
    private void WireForegroundState(Window window)
    {
        var notifications = _services.GetRequiredService<VardyParty.Presentation.MatchEventNotificationPolicy>();
        window.Activated += (_, _) => notifications.IsAppForegrounded = true;
        window.Resumed += (_, _) => notifications.IsAppForegrounded = true;
        window.Stopped += (_, _) => notifications.IsAppForegrounded = false;
        window.Destroying += (_, _) => notifications.IsAppForegrounded = false;

        // Back from minimised: fetch the games and check the LAN local-service at once (Client#454).
        var onReturn = _services.GetRequiredService<VardyParty.Hosting.AppForegroundRefresh>();
        window.Resumed += (_, _) => onReturn.SetForeground(true);
        window.Stopped += (_, _) => onReturn.SetForeground(false);
    }
}
