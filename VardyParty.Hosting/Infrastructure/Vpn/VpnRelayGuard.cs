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
/// - Memory stays bounded on the low-memory exit device: at most <see cref="MaxTrackedHosts"/>
///   failing hosts and <see cref="MaxKnownFamilies"/> opened families are remembered, the
///   oldest dropped first (a dropped host simply starts counting again).
/// Limit: <see cref="FamilyOf"/> is a heuristic, not the public suffix list. It keeps one more
/// label for country-code second levels and for the small <see cref="SharedHostingSuffixes"/>
/// list, so one customer site on those hosts does not vouch for its neighbours; an unlisted
/// shared-hosting suffix still groups all of its customers into one family.
/// </summary>
public sealed class VpnRelayGuard(TimeProvider? time = null)
{
    /// <summary>Failing hosts remembered at once; beyond this the oldest failure is forgotten.</summary>
    public const int MaxTrackedHosts = 512;

    /// <summary>Opened site families remembered at once; beyond this the oldest is forgotten.</summary>
    public const int MaxKnownFamilies = 256;

    /// <summary>
    /// Suffixes under which unrelated customers each get a sub-domain, so the registrable family
    /// is one label more ("a.pages.dev" and "b.pages.dev" are different sites).
    /// </summary>
    private static readonly string[] SharedHostingSuffixes =
    [
        "pages.dev", "workers.dev", "r2.dev", "github.io", "gitlab.io", "netlify.app", "vercel.app",
        "web.app", "firebaseapp.com", "herokuapp.com", "appspot.com", "blogspot.com",
        "cloudfront.net", "azurewebsites.net", "amazonaws.com", "fastly.net", "ts.net",
    ];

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
    private readonly Queue<string> _openedOrder = new();
    private readonly object _gate = new();

    /// <summary>Failing hosts remembered right now (for tests and diagnostics).</summary>
    public int TrackedHosts
    {
        get
        {
            lock (_gate)
            {
                return _hosts.Count;
            }
        }
    }

    /// <summary>Opened site families remembered right now (for tests and diagnostics).</summary>
    public int KnownFamilies
    {
        get
        {
            lock (_gate)
            {
                return _openedFamilies.Count;
            }
        }
    }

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

        // Country-code second levels such as co.uk, com.br, net.au keep one more label, and so
        // do shared-hosting suffixes (the customer label is the site).
        var take = labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        foreach (var suffix in SharedHostingSuffixes)
        {
            if (h.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                take = suffix.Count(c => c == '.') + 2;
                break;
            }
        }

        return string.Join('.', labels[^Math.Min(take, labels.Length)..]);
    }

    public void RecordSuccess(string host)
    {
        lock (_gate)
        {
            var family = FamilyOf(host);
            if (_openedFamilies.Add(family))
            {
                _openedOrder.Enqueue(family);
                while (_openedFamilies.Count > MaxKnownFamilies && _openedOrder.TryDequeue(out var oldest))
                {
                    _openedFamilies.Remove(oldest);
                }
            }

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
                if (_hosts.Count >= MaxTrackedHosts)
                {
                    PruneHosts(now);
                }

                state = new HostState();
                _hosts[host] = state;
            }

            state.LastFailure = now;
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

    /// <summary>
    /// Drops hosts that are not backed off and have not failed for a backoff period; when that
    /// frees nothing, the oldest tenth of the failures. Caller holds the gate.
    /// </summary>
    private void PruneHosts(DateTimeOffset now)
    {
        var stale = _hosts
            .Where(p => p.Value.BackedOffUntil <= now && now - p.Value.LastFailure >= Backoff)
            .Select(p => p.Key)
            .ToList();
        foreach (var key in stale)
        {
            _hosts.Remove(key);
        }

        if (_hosts.Count < MaxTrackedHosts)
        {
            return;
        }

        var oldest = _hosts
            .OrderBy(p => p.Value.LastFailure)
            .Take(Math.Max(1, MaxTrackedHosts / 10))
            .Select(p => p.Key)
            .ToList();
        foreach (var key in oldest)
        {
            _hosts.Remove(key);
        }
    }

    private sealed class HostState
    {
        public DateTimeOffset LastFailure = DateTimeOffset.MinValue;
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
