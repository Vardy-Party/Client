using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.Hosting;

/// <summary>
/// Turns the shared player's facts (on screen, picture, gone) into presence
/// facts and starts the socket. The match is the one picked when the player
/// opened. Announced changes (Client#455) are passed to the games and the VPN
/// server followers.
/// </summary>
public sealed class PresenceRuntime : IPresenceRuntime, IDisposable
{
    private readonly PresenceSession _session;
    private readonly PresenceSocketClient _socket;
    private readonly INativeVideoPlayerService _player;
    private readonly SelectionState _selection;
    private readonly IVpnClientTransport? _vpn;
    private readonly IVpnCoordinator? _coordinator;
    private readonly CatalogChangeFollower? _catalog;
    private readonly IVpnServerChoice? _server;
    private readonly object _routeGate = new();
    private bool _routeUp;
    private readonly ILogger<PresenceRuntime> _logger;
    private int _started;

    public PresenceRuntime(
        PresenceSession session,
        PresenceSocketClient socket,
        INativeVideoPlayerService player,
        SelectionState selection,
        ILogger<PresenceRuntime> logger,
        IVpnClientTransport? vpn = null,
        IVpnCoordinator? coordinator = null,
        CatalogChangeFollower? catalog = null,
        IVpnServerChoice? server = null)
    {
        _session = session;
        _socket = socket;
        _player = player;
        _selection = selection;
        _logger = logger;
        _vpn = vpn;
        _coordinator = coordinator;
        _catalog = catalog;
        _server = server;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _session.ServerChanged += OnServerChanged;
        _player.PlaybackVisibilityChanged += OnPlayerVisibility;
        PlaybackRecoverySignals.PictureConfirmed += OnPicture;
        if (_vpn is not null)
        {
            _vpn.Changed += _socket.Reconnect;
        }

        // The route is verified after the dialer is installed, and only the coordinator says so.
        // The socket is long lived, so it must move then (FirstPartyApiRoutingHandler picks at connect).
        if (_coordinator is not null)
        {
            _routeUp = RouteUp();
            _coordinator.Changed += OnVpnState;
        }

        _socket.Start();
    }

    public void Dispose()
    {
        _session.ServerChanged -= OnServerChanged;
        _player.PlaybackVisibilityChanged -= OnPlayerVisibility;
        PlaybackRecoverySignals.PictureConfirmed -= OnPicture;
        if (_vpn is not null)
        {
            _vpn.Changed -= _socket.Reconnect;
        }

        if (_coordinator is not null)
        {
            _coordinator.Changed -= OnVpnState;
        }
    }

    private bool RouteUp() => _coordinator!.ConnectionState == VpnConnectionState.Connected;

    // Raised for many things besides the connection, from any thread.
    private void OnVpnState()
    {
        lock (_routeGate)
        {
            var up = RouteUp();
            if (up == _routeUp)
            {
                return;
            }

            _routeUp = up;
        }

        _socket.Reconnect();
    }

    // Raised on the socket's own loop: a failure here must not drop the connection.
    private void OnServerChanged(IReadOnlyDictionary<string, long> versions)
    {
        try
        {
            _catalog?.Announced(versions);
            if (versions.TryGetValue(ChangeVersions.VpnBestServer, out var server))
            {
                _server?.Announced(server);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Presence] An announced change was not acted on");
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
