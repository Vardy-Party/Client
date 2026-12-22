using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Presentation;

/// <summary>
/// Client#210: a stream search refused only because the VPN exit was not up yet is run again, once, when the exit
/// connects. Bounded so a player never opens long after the viewer gave up: it lapses after <see cref="Window"/>,
/// when the viewer picks anything, or turns Use VPN off. A refusal of an exit that is up (egress checks, no profile)
/// is never retried. Thread-safe.
/// </summary>
public sealed class VpnExitRetry(TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private Game? _game;
    private DateTimeOffset _armedAt;
    private bool _sawNotConnected;

    /// <summary>A search for <paramref name="game"/> ended; keep it if it was only waiting for the exit.</summary>
    public void Arm(Game game, StreamResolutionOutcome outcome, VpnConnectionState state)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(outcome);

        lock (_gate)
        {
            var waiting = outcome is { VpnRefused: true, UserClosed: false }
                && (string.IsNullOrWhiteSpace(outcome.VpnRefusalText)
                    || string.Equals(outcome.VpnRefusalText, VpnRefusalText.ExitOfflineText, StringComparison.Ordinal));
            _game = waiting ? game : null;
            _armedAt = time.GetUtcNow();
            // "Connected" only counts after a moment of not being connected: a refusal while the chip already says
            // connected must not fire at once and loop.
            _sawNotConnected = state != VpnConnectionState.Connected;
        }
    }

    public void Disarm()
    {
        lock (_gate)
        {
            _game = null;
        }
    }

    /// <summary>The game to search again, at most once, when the exit has just connected; otherwise null.</summary>
    public Game? TakeWhenExitConnects(VpnConnectionState state, bool wantsVpn)
    {
        lock (_gate)
        {
            if (_game is null)
            {
                return null;
            }

            if (!wantsVpn || time.GetUtcNow() - _armedAt > Window)
            {
                _game = null;
                return null;
            }

            if (state != VpnConnectionState.Connected)
            {
                _sawNotConnected = true;
                return null;
            }

            if (!_sawNotConnected)
            {
                return null;
            }

            var game = _game;
            _game = null;
            return game;
        }
    }
}
