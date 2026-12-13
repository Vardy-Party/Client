namespace VardyParty.Hosting;

/// <summary>
/// Delay policy for restarting a tunnel process that died on its own: 1s, 2s,
/// 4s, then capped at 30s. The delay applies before every attempt, so a
/// process that becomes ready and dies again immediately still backs off. The
/// failure streak only resets once a started process has stayed up for
/// <see cref="StableUptime"/>.
/// </summary>
internal sealed class TunnelRestartBackoff
{
    public static readonly TimeSpan StableUptime = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(30);

    private int _streak;
    private DateTimeOffset? _lastStartedUtc;

    /// <summary>The delay to wait before the next restart attempt.</summary>
    public TimeSpan NextDelay(DateTimeOffset now)
    {
        // The uptime check applies to the first attempt after a successful
        // start only; failed starts must not look like a long-lived process.
        if (_lastStartedUtc is { } started)
        {
            if (now - started >= StableUptime)
            {
                _streak = 0;
            }

            _lastStartedUtc = null;
        }

        _streak++;
        var seconds = Math.Pow(2, Math.Min(_streak - 1, 5));
        var delay = TimeSpan.FromSeconds(seconds);
        return delay > Cap ? Cap : delay;
    }

    /// <summary>A restart attempt produced a running process.</summary>
    public void MarkStarted(DateTimeOffset now) => _lastStartedUtc = now;
}
