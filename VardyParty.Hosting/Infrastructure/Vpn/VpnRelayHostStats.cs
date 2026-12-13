using System.Collections.Concurrent;

namespace VardyParty.Hosting;

/// <summary>
/// Per-host counts of relay opens the exit carried for LocalService (opened / failed).
/// Written to the device log so a "tunnel connection failed" page can be traced to
/// the host and the exit's answer.
/// </summary>
public sealed class VpnRelayHostStats
{
    private readonly ConcurrentDictionary<string, Counts> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private int _total;

    public int Total => Volatile.Read(ref _total);

    public Counts Record(string? host, bool opened)
    {
        var counts = _hosts.GetOrAdd(string.IsNullOrWhiteSpace(host) ? "(none)" : host.Trim(), _ => new Counts());
        counts.Add(opened);
        Interlocked.Increment(ref _total);
        return counts;
    }

    public Counts? For(string host) => _hosts.TryGetValue(host, out var counts) ? counts : null;

    public string Summary(int top = 20) => string.Join(", ", _hosts
        .OrderByDescending(kv => kv.Value.Opened + kv.Value.Failed)
        .Take(top)
        .Select(kv => $"{kv.Key} {kv.Value}"));

    /// <summary>Exception text without the provider's name (log hygiene).</summary>
    public static string Describe(Exception ex) =>
        System.Text.RegularExpressions.Regex.Replace(
            $"{ex.GetType().Name}: {ex.Message}",
            "mullvad",
            "VPN",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public sealed class Counts
    {
        private int _opened;
        private int _failed;

        public int Opened => Volatile.Read(ref _opened);
        public int Failed => Volatile.Read(ref _failed);

        internal void Add(bool opened)
        {
            if (opened)
                Interlocked.Increment(ref _opened);
            else
                Interlocked.Increment(ref _failed);
        }

        public override string ToString() => $"opened {Opened} failed {Failed}";
    }
}
