using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace VardyParty.Hosting;

/// <summary>
/// Which other devices are using this device's VPN exit, counted by caller address. The exit
/// proxy reports each caller's address when a relayed connection opens and closes; a caller
/// counts while it holds a connection open and for <see cref="Window"/> after its last one, so a
/// device that streams in short bursts does not flicker in and out. Two devices behind one
/// address (a NAT, a shared VPN) read as one, and this device's own addresses (loopback and every
/// local interface, which is how its own carrier and a LocalService on the same machine reach the
/// proxy) are never counted.
/// </summary>
public sealed class ExitPeerTracker
{
    /// <summary>How long a caller still counts after its last relayed connection closed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<IPAddress, bool> _isOwnAddress;
    private readonly Dictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private int _lastCount;
    private int _ownOpen;
    private DateTimeOffset _ownSeen = DateTimeOffset.MinValue;

    /// <param name="now">Clock; defaults to UTC now.</param>
    /// <param name="isOwnAddress">Whether an address belongs to this device; defaults to its loopback and interface addresses.</param>
    public ExitPeerTracker(Func<DateTimeOffset>? now = null, Func<IPAddress, bool>? isOwnAddress = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _isOwnAddress = isOwnAddress ?? LocalAddresses.Contains;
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

    /// <summary>
    /// A caller on this device's own address (a LocalService on the same machine) holds a relayed
    /// connection, or did within <see cref="Window"/>. Never part of <see cref="Count"/>.
    /// </summary>
    public bool OwnAddressActive
    {
        get
        {
            lock (_gate)
            {
                return _ownOpen > 0 || _now() - _ownSeen <= Window;
            }
        }
    }

    public void Opened(string? peer)
    {
        if (!IsCountable(peer, out var key))
        {
            NoteOwn(peer, 1);
            return;
        }

        lock (_gate)
        {
            var now = _now();
            _peers.TryGetValue(key, out var current);
            _peers[key] = new Peer(current.Open + 1, now);
        }

        Notify();
    }

    public void Closed(string? peer)
    {
        if (!IsCountable(peer, out var key))
        {
            NoteOwn(peer, -1);
            return;
        }

        lock (_gate)
        {
            var now = _now();
            if (_peers.TryGetValue(key, out var current))
            {
                _peers[key] = new Peer(Math.Max(0, current.Open - 1), now);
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
            _ownOpen = 0;
            _ownSeen = DateTimeOffset.MinValue;
        }

        Notify();
    }

    private void NoteOwn(string? peer, int change)
    {
        if (string.IsNullOrWhiteSpace(peer))
        {
            return;
        }

        lock (_gate)
        {
            _ownOpen = Math.Max(0, _ownOpen + change);
            _ownSeen = _now();
        }
    }

    /// <summary>False for an unknown caller and for this device's own addresses.</summary>
    private bool IsCountable(string? peer, out string key)
    {
        key = peer ?? string.Empty;
        if (string.IsNullOrWhiteSpace(peer))
        {
            return false;
        }

        return !IPAddress.TryParse(peer, out var address) || !_isOwnAddress(address);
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

/// <summary>The addresses this device holds: loopback plus every unicast address on its interfaces.</summary>
internal static class LocalAddresses
{
    private static readonly long MaxAgeMs = (long)TimeSpan.FromSeconds(30).TotalMilliseconds;
    private static readonly object Gate = new();
    private static HashSet<IPAddress> _cached = [];
    private static long _cachedAt = long.MinValue / 2;

    public static bool Contains(IPAddress address)
    {
        var normalised = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalised) || Snapshot().Contains(normalised);
    }

    private static HashSet<IPAddress> Snapshot()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _cachedAt < MaxAgeMs)
            {
                return _cached;
            }

            var found = new HashSet<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        var a = unicast.Address;
                        found.Add(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a);
                    }
                }
            }
            catch (Exception ex) when (ex is NetworkInformationException or SocketException or PlatformNotSupportedException)
            {
                // No interface list: only loopback is treated as this device.
            }

            _cached = found;
            _cachedAt = now;
            return found;
        }
    }
}
