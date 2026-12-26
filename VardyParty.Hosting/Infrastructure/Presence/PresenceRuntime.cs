using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.Hosting;

/// <summary>
/// Turns the shared player's facts (on screen, picture, gone) into presence
/// facts and starts the socket. The match is the one picked when the player
/// opened.
/// </summary>
public sealed class PresenceRuntime : IPresenceRuntime, IDisposable
{
    private readonly PresenceSession _session;
    private readonly PresenceSocketClient _socket;
    private readonly INativeVideoPlayerService _player;
    private readonly SelectionState _selection;
    private readonly IVpnClientTransport? _vpn;
    private readonly ILogger<PresenceRuntime> _logger;
    private int _started;

    public PresenceRuntime(
        PresenceSession session,
        PresenceSocketClient socket,
        INativeVideoPlayerService player,
        SelectionState selection,
        ILogger<PresenceRuntime> logger,
        IVpnClientTransport? vpn = null)
    {
        _session = session;
        _socket = socket;
        _player = player;
        _selection = selection;
        _logger = logger;
        _vpn = vpn;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _player.PlaybackVisibilityChanged += OnPlayerVisibility;
        PlaybackRecoverySignals.PictureConfirmed += OnPicture;
        if (_vpn is not null)
        {
            _vpn.Changed += _socket.Reconnect;
        }

        _socket.Start();
    }

    public void Dispose()
    {
        _player.PlaybackVisibilityChanged -= OnPlayerVisibility;
        PlaybackRecoverySignals.PictureConfirmed -= OnPicture;
        if (_vpn is not null)
        {
            _vpn.Changed -= _socket.Reconnect;
        }
    }

    // Raised on the player's own path: presence must never break it.
    private void OnPlayerVisibility(object? sender, bool visible)
    {
        try
        {
            if (visible)
            {
                _session.PlayerShown(PresenceMatchKey.For(_selection.CurrentGame));
            }
            else
            {
                _session.PlayerClosed();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Presence] Player state was not noted");
        }
    }

    private void OnPicture() => _session.PictureConfirmed();
}
