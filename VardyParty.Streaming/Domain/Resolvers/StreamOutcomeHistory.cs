namespace VardyParty.Streaming;

/// <summary>
/// This device's own memory of which stream pages worked (find-streams order,
/// "known working first"). Three facts per page host: when a page last worked
/// for a match, when the host last worked at all, and its recent failures
/// (no player, 404, timeout...). Kept on the device only; it is never sent
/// anywhere. Optional JSON file so it survives restarts.
/// </summary>
public sealed class StreamOutcomeHistory
{
    /// <summary>A page that worked for this match this recently counts as "working here".</summary>
    public static readonly TimeSpan WorkedHereWindow = TimeSpan.FromHours(6);

    /// <summary>A host that worked on any match this recently counts as "worked before".</summary>
    public static readonly TimeSpan HostSuccessWindow = TimeSpan.FromDays(30);

    /// <summary>Failures this recent count towards demotion.</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromHours(6);

    /// <summary>Failures since the host last worked that demote it.</summary>
    public const int DemoteAfterFailures = 2;

    /// <summary>
    /// CLI-RB-02: how long a verdict taken with VPN off is remembered as the host's
    /// "without VPN" outcome. Route badges come only from this history, never a direct probe.
    /// </summary>
    public static readonly TimeSpan WithoutVpnWindow = TimeSpan.FromDays(30);

    private const int MaxFailuresKept = 8;
    private const int MaxHostsKept = 500;

    private readonly object _gate = new();
    private readonly string? _filePath;
    private readonly Func<DateTimeOffset> _clock;
    private State _state = new();

    public StreamOutcomeHistory()
        : this(null, null)
    {
    }

    private StreamOutcomeHistory(string? filePath, Func<DateTimeOffset>? clock)
    {
        _filePath = filePath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    /// <summary>History kept in <paramref name="filePath"/> (best effort; a bad file starts empty).</summary>
    public static StreamOutcomeHistory ForFile(string filePath) => new(filePath, null);

    /// <summary>Test seam: in-memory history on a fixed clock.</summary>
    internal static StreamOutcomeHistory ForTests(Func<DateTimeOffset> clock) => new(null, clock);

    public static string MatchKey(string? league, string? home, string? away) =>
        $"{league?.Trim().ToLowerInvariant()}|{home?.Trim().ToLowerInvariant()}|{away?.Trim().ToLowerInvariant()}";

    public static string HostOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return string.Empty;
        var host = uri.Host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    private static string PageKey(string matchKey, string url, string? streamName) =>
        $"{matchKey}|{StreamHealthIdentity.NormalizeStreamUrl(url)}|{streamName?.Trim().ToLowerInvariant()}";

    /// <summary>
    /// Records one verdict ("working" or "failed"); other statuses are ignored.
    /// <paramref name="viaVpn"/> says which route the verdict was taken on (null: unknown);
    /// only a <c>false</c> one feeds the "without VPN" history (CLI-RB-02).
    /// </summary>
    public void Record(string matchKey, string? url, string? streamName, string? status, bool? viaVpn = null)
    {
        var host = HostOf(url);
        if (host.Length == 0)
            return;

        var working = string.Equals(status, "working", StringComparison.OrdinalIgnoreCase);
        var failed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
        if (!working && !failed)
            return;

        var now = _clock();
        lock (_gate)
        {
            if (!_state.Hosts.TryGetValue(host, out var entry))
            {
                entry = new HostEntry();
                _state.Hosts[host] = entry;
            }

            if (working)
            {
                entry.LastSuccess = now;
                entry.Failures.Clear();
                _state.WorkedPages[PageKey(matchKey, url!, streamName)] = now;
                if (viaVpn == false)
                    entry.DirectLastSuccess = now;
            }
            else
            {
                entry.Failures.Add(now);
                if (entry.Failures.Count > MaxFailuresKept)
                    entry.Failures.RemoveRange(0, entry.Failures.Count - MaxFailuresKept);
                if (viaVpn == false)
                    entry.DirectLastFailure = now;
            }

            Prune(now);
            Save();
        }
    }

    /// <summary>
    /// Client#456: what was measured through another exit no longer counts. Forgets the recent failures
    /// and "worked here" marks; the longer host history and the "without VPN" outcomes stay.
    /// </summary>
    public void ForgetRecent()
    {
        lock (_gate)
        {
            _state.WorkedPages.Clear();
            foreach (var entry in _state.Hosts.Values)
                entry.Failures.Clear();
            Save();
        }
    }

    public bool WorkedHereRecently(string matchKey, string? url, string? streamName)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        lock (_gate)
        {
            return _state.WorkedPages.TryGetValue(PageKey(matchKey, url, streamName), out var at)
                   && _clock() - at <= WorkedHereWindow;
        }
    }

    public bool HostWorkedBefore(string? url)
    {
        var host = HostOf(url);
        lock (_gate)
        {
            return host.Length > 0
                   && _state.Hosts.TryGetValue(host, out var entry)
                   && entry.LastSuccess is { } at
                   && _clock() - at <= HostSuccessWindow;
        }
    }

    /// <summary>
    /// True when the host failed <see cref="DemoteAfterFailures"/> or more times in
    /// <see cref="FailureWindow"/> without working since (a success clears its failures).
    /// </summary>
    public bool IsHostDemoted(string? url)
    {
        var host = HostOf(url);
        lock (_gate)
        {
            if (host.Length == 0 || !_state.Hosts.TryGetValue(host, out var entry))
                return false;
            var now = _clock();
            return entry.Failures.Count(at => now - at <= FailureWindow) >= DemoteAfterFailures;
        }
    }

    /// <summary>
    /// CLI-RB-02: true when this device's last verdict for the host taken with VPN off, within
    /// <see cref="WithoutVpnWindow"/>, was a failure. Answered from history only.
    /// </summary>
    public bool FailedWithoutVpn(string? url)
    {
        var host = HostOf(url);
        lock (_gate)
        {
            if (host.Length == 0 || !_state.Hosts.TryGetValue(host, out var entry)
                || entry.DirectLastFailure is not { } failed
                || _clock() - failed > WithoutVpnWindow)
                return false;
            return entry.DirectLastSuccess is not { } worked || worked < failed;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var stale in _state.WorkedPages.Where(kv => now - kv.Value > WorkedHereWindow).Select(kv => kv.Key).ToList())
            _state.WorkedPages.Remove(stale);

        foreach (var entry in _state.Hosts.Values)
            entry.Failures.RemoveAll(at => now - at > FailureWindow);

        foreach (var entry in _state.Hosts.Values)
        {
            if (entry.DirectLastFailure is { } df && now - df > WithoutVpnWindow)
                entry.DirectLastFailure = null;
            if (entry.DirectLastSuccess is { } ds && now - ds > WithoutVpnWindow)
                entry.DirectLastSuccess = null;
        }

        foreach (var dead in _state.Hosts
                     .Where(kv => kv.Value.Failures.Count == 0
                                  && kv.Value.DirectLastFailure is null
                                  && (kv.Value.LastSuccess is null || now - kv.Value.LastSuccess > HostSuccessWindow))
                     .Select(kv => kv.Key).ToList())
            _state.Hosts.Remove(dead);

        if (_state.Hosts.Count > MaxHostsKept)
        {
            foreach (var oldest in _state.Hosts
                         .OrderBy(kv => kv.Value.LastSuccess ?? DateTimeOffset.MinValue)
                         .Take(_state.Hosts.Count - MaxHostsKept)
                         .Select(kv => kv.Key).ToList())
                _state.Hosts.Remove(oldest);
        }
    }

    // Plain tab-separated lines (no reflection JSON, so trimming on Android is safe):
    //   H<TAB>host<TAB>lastSuccessUnixMs-or-empty<TAB>fail1UnixMs,fail2UnixMs[<TAB>directSuccess<TAB>directFailure]
    //   P<TAB>pageKey<TAB>workedUnixMs
    private void Load()
    {
        if (string.IsNullOrEmpty(_filePath) || !File.Exists(_filePath))
            return;
        try
        {
            var state = new State();
            foreach (var line in File.ReadAllLines(_filePath))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 4 && parts[0] == "H" && parts[1].Length > 0)
                {
                    var entry = new HostEntry
                    {
                        LastSuccess = long.TryParse(parts[2], out var ok) ? DateTimeOffset.FromUnixTimeMilliseconds(ok) : null,
                        // Older files have four columns: no "without VPN" history yet.
                        DirectLastSuccess = parts.Length >= 6 && long.TryParse(parts[4], out var ds) ? DateTimeOffset.FromUnixTimeMilliseconds(ds) : null,
                        DirectLastFailure = parts.Length >= 6 && long.TryParse(parts[5], out var df) ? DateTimeOffset.FromUnixTimeMilliseconds(df) : null
                    };
                    foreach (var f in parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
                        if (long.TryParse(f, out var ms))
                            entry.Failures.Add(DateTimeOffset.FromUnixTimeMilliseconds(ms));
                    state.Hosts[parts[1]] = entry;
                }
                else if (parts.Length >= 3 && parts[0] == "P" && long.TryParse(parts[2], out var at))
                {
                    state.WorkedPages[parts[1]] = DateTimeOffset.FromUnixTimeMilliseconds(at);
                }
            }

            _state = state;
        }
        catch
        {
            _state = new State();
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_filePath))
            return;
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var lines = new List<string>(_state.Hosts.Count + _state.WorkedPages.Count);
            foreach (var (host, entry) in _state.Hosts)
            {
                lines.Add(string.Join('\t',
                    "H",
                    host,
                    entry.LastSuccess?.ToUnixTimeMilliseconds().ToString() ?? string.Empty,
                    string.Join(',', entry.Failures.Select(f => f.ToUnixTimeMilliseconds())),
                    entry.DirectLastSuccess?.ToUnixTimeMilliseconds().ToString() ?? string.Empty,
                    entry.DirectLastFailure?.ToUnixTimeMilliseconds().ToString() ?? string.Empty));
            }

            foreach (var (key, at) in _state.WorkedPages)
            {
                if (!key.Contains('\t') && !key.Contains('\n'))
                    lines.Add(string.Join('\t', "P", key, at.ToUnixTimeMilliseconds()));
            }

            var temp = _filePath + ".tmp";
            File.WriteAllLines(temp, lines);
            File.Move(temp, _filePath, overwrite: true);
        }
        catch
        {
            // Best effort: ordering still works from memory this session.
        }
    }

    private sealed class State
    {
        public Dictionary<string, HostEntry> Hosts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTimeOffset> WorkedPages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class HostEntry
    {
        public DateTimeOffset? LastSuccess { get; set; }
        public List<DateTimeOffset> Failures { get; set; } = new();
        public DateTimeOffset? DirectLastSuccess { get; set; }
        public DateTimeOffset? DirectLastFailure { get; set; }
    }
}
