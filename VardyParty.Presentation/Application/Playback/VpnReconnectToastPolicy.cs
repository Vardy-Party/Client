using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>
/// Shared policy for the "VPN reconnecting" toast shown over the picture on
/// every platform (Windows, Android / Android TV, Linux). Hosts only report
/// facts and render; the decisions live here so the three heads cannot drift:
///
/// - The toast is visible ONLY while a stream is playing AND the VPN is
///   <see cref="VpnConnectionState.Reconnecting"/>. On the home board (no
///   stream playing) the games-API banner covers an unreachable service.
/// - There is no timeout. It goes away when the VPN is Connected again, as
///   soon as VPN is turned off, or as soon as the player closes.
/// - While it is visible every other toast is cancelled and blocked
///   (<see cref="BlocksOtherToasts"/>): match-event toasts (events arriving
///   meanwhile are dropped at the source by
///   <see cref="MatchEventNotificationPolicy.ShouldPresent"/>, never queued),
///   the stream toast (<see cref="PlaybackChromePresenter"/>) and the
///   platform error / switch toasts.
/// - It is chrome only. Playback rides its buffer: nothing here switches the
///   stream, marks it dead, reloads a playlist or replays footage
///   (docs/STREAM_PLAYBACK_RULES.md). The policy has no hook into playback.
///
/// The playing fact is the same one <see cref="MatchEventNotificationPolicy.IsPlaybackActive"/>
/// already carries (the policy forwards it), so there is a single signal.
/// A process-wide singleton subscribes once to <see cref="IVpnCoordinator.Changed"/>;
/// hosts subscribe to <see cref="VisibilityChanged"/> for the life of one
/// player and unsubscribe when it closes.
/// </summary>
public sealed class VpnReconnectToastPolicy : IDisposable
{
    /// <summary>The text every platform renders.</summary>
    public const string Text = "VPN reconnecting…";

    private readonly IVpnCoordinator? _vpn;
    private readonly object _gate = new();
    private bool _playbackActive;
    private VpnConnectionState _vpnState;

    public VpnReconnectToastPolicy(IVpnCoordinator? vpn = null)
    {
        _vpn = vpn;
        if (_vpn is not null)
        {
            _vpnState = _vpn.ConnectionState;
            _vpn.Changed += OnVpnChanged;
        }
    }

    /// <summary>
    /// Raised (possibly off the UI thread; hosts marshal) whenever
    /// <see cref="IsVisible"/> changes. Handlers re-read <see cref="IsVisible"/>
    /// rather than trust a payload, so two racing updates cannot apply out of order.
    /// </summary>
    public event Action? VisibilityChanged;

    /// <summary>A stream is playing (the native player is on screen).</summary>
    public bool IsPlaybackActive
    {
        get
        {
            lock (_gate)
            {
                return _playbackActive;
            }
        }
        set => Update(playbackActive: value, state: null);
    }

    /// <summary>The VPN state this policy last saw.</summary>
    public VpnConnectionState VpnState
    {
        get
        {
            lock (_gate)
            {
                return _vpnState;
            }
        }
    }

    /// <summary>The toast must be on screen.</summary>
    public bool IsVisible
    {
        get
        {
            lock (_gate)
            {
                return Compute(_playbackActive, _vpnState);
            }
        }
    }

    /// <summary>
    /// Every other toast (match event, stream, error / switch) is cancelled
    /// and must not show while this is true.
    /// </summary>
    public bool BlocksOtherToasts => IsVisible;

    /// <summary>Feeds a VPN state directly (tests and heads without a coordinator).</summary>
    public void SetVpnState(VpnConnectionState state) => Update(playbackActive: null, state);

    public void Dispose()
    {
        if (_vpn is not null)
        {
            _vpn.Changed -= OnVpnChanged;
        }
    }

    private static bool Compute(bool playbackActive, VpnConnectionState state) =>
        playbackActive && state == VpnConnectionState.Reconnecting;

    private void OnVpnChanged()
    {
        if (_vpn is not null)
        {
            Update(playbackActive: null, _vpn.ConnectionState);
        }
    }

    private void Update(bool? playbackActive, VpnConnectionState? state)
    {
        bool before;
        bool after;
        lock (_gate)
        {
            before = Compute(_playbackActive, _vpnState);
            if (playbackActive is { } playing)
            {
                _playbackActive = playing;
            }

            if (state is { } next)
            {
                _vpnState = next;
            }

            after = Compute(_playbackActive, _vpnState);
        }

        if (before != after)
        {
            VisibilityChanged?.Invoke();
        }
    }
}
