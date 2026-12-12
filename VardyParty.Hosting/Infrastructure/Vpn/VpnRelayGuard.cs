namespace VardyParty.Hosting;

/// <summary>
/// Keeps the exit device's relay load bounded (TV 296, 6 Dec 2026: LocalService's browser
/// opened dozens of tracker connections at once through the TV, each failing after seconds;
/// the TV hit 200% CPU and the player stopped answering input).
/// - At most <see cref="MaxConcurrentDials"/> relays are being dialled at once; the rest wait
///   inside their own open timeout.
/// - A host that failed <see cref="FailuresBeforeBackoff"/> times in a row is refused at once
///   for <see cref="Backoff"/> (no dial), instead of a retry storm; one success clears it.
/// - A host's failure is logged as a warning at most once per <see cref="LogEvery"/>; the
///   rest go to debug (the per-host counts summary still has every failure).
/// - Hosts in a site family that has already opened through this exit (the page's own
///   servers, stream and player hosts: e.g. statics2.tcpwe138stya.ru once logos1 or
///   apis-data on tcpwe138stya.ru opened) are never backed off and never queue behind the
///   dial cap: the cap and backoff are for never-reached hosts (ads, trackers), 6 Dec 2026 21:08.
/// </summary>
public sealed class VpnRelayGuard(TimeProvider? time = null)
{
    public const int MaxConcurrentDials = 8;

    /// <summary>
    /// Relays open at once for hosts that have never opened through this exit. Hosts of a
    /// family that has opened (the page's own servers, the stream) are not counted.
    /// </summary>
    public const int MaxActiveRelays = 24;
    public const int FailuresBeforeBackoff = 3;
    public static readonly TimeSpan Backoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LogEvery = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _dials = new(MaxConcurrentDials, MaxConcurrentDials);
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _openedFamilies = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>Dials in flight right now (for tests and diagnostics).</summary>
    public int DialsInFlight => MaxConcurrentDials - _dials.CurrentCount;

    private int _activeRelays;

    /// <summary>Relays held open right now by hosts that are subject to <see cref="MaxActiveRelays"/>.</summary>
    public int ActiveRelays => Volatile.Read(ref _activeRelays);

    /// <summary>
    /// A relay slot for <paramref name="host"/>, held until disposed; null when
    /// <see cref="MaxActiveRelays"/> never-reached hosts are already open (the caller
    /// answers open-failed). Hosts of a family that already opened are never refused.
    /// </summary>
    public IDisposable? TryEnterRelay(string host)
    {
        if (IsKnownGood(host))
        {
            return NoSlot.Instance;
        }

        if (Interlocked.Increment(ref _activeRelays) > MaxActiveRelays)
        {
            Interlocked.Decrement(ref _activeRelays);
            return null;
        }

        return new RelaySlot(this);
    }

    private sealed class RelaySlot(VpnRelayGuard guard) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref guard._activeRelays);
            }
        }
    }

    /// <summary>Waits for a dial slot; dispose the result when the dial has finished.</summary>
    public async Task<IDisposable> EnterDialAsync(CancellationToken cancellationToken)
    {
        await _dials.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Slot(_dials);
    }

    /// <summary>
    /// A dial slot for <paramref name="host"/>: hosts of a family that already opened through
    /// this exit go straight through; others wait for one of the capped slots.
    /// </summary>
    public Task<IDisposable> EnterDialAsync(string host, CancellationToken cancellationToken) =>
        IsKnownGood(host) ? Task.FromResult<IDisposable>(NoSlot.Instance) : EnterDialAsync(cancellationToken);

    /// <summary>True when a host of <paramref name="host"/>'s site family has opened through this exit.</summary>
    public bool IsKnownGood(string host)
    {
        lock (_gate)
        {
            return _openedFamilies.Contains(FamilyOf(host));
        }
    }

    /// <summary>True while <paramref name="host"/> is backed off: answer open-failed without dialling.</summary>
    public bool IsBackedOff(string host)
    {
        lock (_gate)
        {
            return !_openedFamilies.Contains(FamilyOf(host))
                && _hosts.TryGetValue(host, out var state)
                && state.BackedOffUntil > _time.GetUtcNow();
        }
    }

    /// <summary>
    /// The registrable part of a host name ("statics2.tcpwe138stya.ru" -> "tcpwe138stya.ru",
    /// "a.b.co.uk" -> "b.co.uk"); IP literals are their own family.
    /// </summary>
    public static string FamilyOf(string host)
    {
        var h = (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0 || System.Net.IPAddress.TryParse(h.Trim('[', ']'), out _))
        {
            return h;
        }

        var labels = h.Split('.');
        if (labels.Length <= 2)
        {
            return h;
        }

        // Country-code second levels such as co.uk, com.br, net.au keep one more label.
        var take = labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join('.', labels[^take..]);
    }

    public void RecordSuccess(string host)
    {
        lock (_gate)
        {
            _openedFamilies.Add(FamilyOf(host));
            if (_hosts.TryGetValue(host, out var state))
            {
                state.Consecutive = 0;
                state.BackedOffUntil = DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>Counts a failure; returns true when this one should be logged as a warning.</summary>
    public bool RecordFailure(string host)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var state))
            {
                state = new HostState();
                _hosts[host] = state;
            }

            state.Consecutive++;
            if (state.Consecutive >= FailuresBeforeBackoff)
            {
                state.BackedOffUntil = now + Backoff;
                state.Consecutive = 0;
            }

            if (now - state.LastLogged >= LogEvery)
            {
                state.LastLogged = now;
                return true;
            }

            return false;
        }
    }

    private sealed class HostState
    {
        public int Consecutive;
        public DateTimeOffset BackedOffUntil = DateTimeOffset.MinValue;
        public DateTimeOffset LastLogged = DateTimeOffset.MinValue;
    }

    private sealed class NoSlot : IDisposable
    {
        public static readonly NoSlot Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class Slot(SemaphoreSlim dials) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                dials.Release();
            }
        }
    }
}
