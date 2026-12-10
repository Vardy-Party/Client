namespace VardyParty.Hosting;

/// <summary>
/// Which other devices are using this device's VPN exit. The exit proxy reports each caller's
/// address when a relayed connection opens and closes; a caller counts while it holds a
/// connection open and for <see cref="Window"/> after its last one, so a device that streams in
/// short bursts does not flicker in and out.
/// </summary>
public sealed class ExitPeerTracker
{
    /// <summary>How long a caller still counts after its last relayed connection closed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private int _lastCount;

    public ExitPeerTracker(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Raised when the number of devices using this exit changes.</summary>
    public event Action? Changed;

    /// <summary>Devices holding a relayed connection, or seen within <see cref="Window"/>.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return CountLocked(_now());
            }
        }
    }

    public void Opened(string? peer)
    {
        if (string.IsNullOrWhiteSpace(peer))
        {
            return;
        }

        lock (_gate)
        {
            var now = _now();
            _peers.TryGetValue(peer, out var current);
            _peers[peer] = new Peer(current.Open + 1, now);
        }

        Notify();
    }

    public void Closed(string? peer)
    {
        if (string.IsNullOrWhiteSpace(peer))
        {
            return;
        }

        lock (_gate)
        {
            var now = _now();
            if (_peers.TryGetValue(peer, out var current))
            {
                _peers[peer] = new Peer(Math.Max(0, current.Open - 1), now);
            }
        }

        Notify();
    }

    /// <summary>Drops callers whose window has passed and raises <see cref="Changed"/> if the count moved.</summary>
    public void Refresh() => Notify();

    /// <summary>Forgets every caller (the exit stopped), so a restarted exit starts from none.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _peers.Clear();
        }

        Notify();
    }

    private void Notify()
    {
        bool changed;
        lock (_gate)
        {
            var now = _now();
            foreach (var key in _peers.Where(p => p.Value.Open == 0 && now - p.Value.LastSeen > Window)
                         .Select(p => p.Key).ToList())
            {
                _peers.Remove(key);
            }

            var count = CountLocked(now);
            changed = count != _lastCount;
            _lastCount = count;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    private int CountLocked(DateTimeOffset now) =>
        _peers.Count(p => p.Value.Open > 0 || now - p.Value.LastSeen <= Window);

    private readonly record struct Peer(int Open, DateTimeOffset LastSeen);
}
