using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>
/// Decides how a detected match event (goal / extra time / penalties / full time) is
/// delivered. The user-decided table (see the notification matrix in
/// docs/architecture/homepage-maui-avalonia.md):
///
/// - App foregrounded AND homepage is the active surface (no stream playing):
///   sting + toast + card flash.
/// - Stream playing (native player open): toast + flash for OTHER games,
///   never for the fixture whose stream is on screen; NO audio.
/// - App minimized/background: nothing at all — events are dropped, never
///   queued for a catch-up on resume.
/// - While the "VPN reconnecting" toast is up (see
///   <see cref="VpnReconnectToastPolicy"/>) every other toast is blocked: events
///   are dropped exactly like the backgrounded case, never queued.
/// - The "Goal notifications" toggle (default ON, persisted like the UI
///   sounds toggle) gates everything; the separate "UI sounds" toggle still
///   gates the sting's AUDIO on top (enforced by UiSoundService, which the
///   audio is routed through).
///
/// Heads own the inputs: window lifecycle events set
/// <see cref="IsAppForegrounded"/> (Activated/Resumed = foregrounded,
/// Stopped = background; Deactivated — focus lost while still visible, e.g.
/// the desktop head's native VLC window taking focus — deliberately does NOT
/// count as background, or the "playing → toast only" row could never
/// deliver on desktop), and the existing playback-visibility wiring sets
/// <see cref="IsPlaybackActive"/>. <c>SelectionState.CurrentGame</c> is the
/// watched fixture while a stream is up.
/// </summary>
public sealed class MatchEventNotificationPolicy
{
    private readonly ISoundPreferencesStore _preferences;
    private readonly VpnReconnectToastPolicy? _reconnectToast;
    private readonly object _gate = new();
    private bool? _enabledCache;

    public MatchEventNotificationPolicy(
        ISoundPreferencesStore preferences,
        VpnReconnectToastPolicy? reconnectToast = null)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _reconnectToast = reconnectToast;
    }

    /// <summary>App window is visible (not stopped/minimized). Heads keep this current.</summary>
    public bool IsAppForegrounded { get; set; } = true;

    /// <summary>
    /// The native stream player is on screen (same signal that suppresses UI
    /// blips). Also forwarded to <see cref="VpnReconnectToastPolicy"/>, so
    /// there is one "playing" fact for every toast rule.
    /// </summary>
    public bool IsPlaybackActive
    {
        get => _playbackActive;
        set
        {
            _playbackActive = value;
            if (_reconnectToast is not null)
            {
                _reconnectToast.IsPlaybackActive = value;
            }
        }
    }

    private volatile bool _playbackActive;

    /// <summary>The "VPN reconnecting" toast is up: every other toast is blocked.</summary>
    public bool IsReconnectToastBlockingToasts => _reconnectToast?.BlocksOtherToasts == true;

    /// <summary>Settings: the persisted "Goal notifications" switch (default ON).</summary>
    public bool NotificationsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _enabledCache ??= _preferences.LoadGoalNotificationsEnabled();
            }
        }
    }

    /// <summary>Persists the toggle.</summary>
    public void SetNotificationsEnabled(bool enabled)
    {
        lock (_gate)
        {
            _enabledCache = enabled;
        }

        _preferences.SaveGoalNotificationsEnabled(enabled);
    }

    /// <summary>
    /// Toast + card flash may show. False drops the event entirely (no
    /// catch-up on resume), also while the VPN-reconnecting toast is up.
    /// </summary>
    public bool ShouldPresent => NotificationsEnabled && IsAppForegrounded && !IsReconnectToastBlockingToasts;

    /// <summary>
    /// The sting may play (route it through UiSoundService, which adds the
    /// "UI sounds" toggle and playback suppression on top).
    /// </summary>
    public bool ShouldPlayAudio => ShouldPresent && !IsPlaybackActive;

    /// <summary>
    /// Per-event gate on top of <see cref="ShouldPresent"/>: while a stream
    /// is playing, the watched fixture is silent (the viewer can see the
    /// goal). Other live games still toast.
    /// </summary>
    public bool ShouldPresentEvent(MatchEvent matchEvent, Game? watchingGame)
    {
        ArgumentNullException.ThrowIfNull(matchEvent);

        if (!ShouldPresent)
            return false;

        return !(IsPlaybackActive && HomePlaybackIntent.SameGame(watchingGame, matchEvent.Game));
    }
}

