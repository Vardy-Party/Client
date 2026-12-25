using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace VardyParty.Hosting;

/// <summary>
/// The last lines the tunnel program printed, kept so a failed start can say why (Client#364).
/// Every line is redacted as it arrives: no keys, addresses, host names or user folder.
/// </summary>
internal sealed partial class TunnelStartLog
{
    private const int MaxLines = 20;
    private const int MaxLineLength = 200;

    private readonly Queue<string> _lines = new();

    public void Add(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Contains("Health metric request", StringComparison.Ordinal))
        {
            return;
        }

        var safe = Redact(line.Trim());
        if (safe.Length > MaxLineLength)
        {
            safe = safe[..MaxLineLength] + "…";
        }

        lock (_lines)
        {
            _lines.Enqueue(safe);
            if (_lines.Count > MaxLines)
            {
                _lines.Dequeue();
            }
        }
    }

    public override string ToString()
    {
        lock (_lines)
        {
            return _lines.Count == 0 ? "(nothing)" : string.Join(" | ", _lines);
        }
    }

    internal static string Redact(string line)
    {
        if (ConfigSecret().IsMatch(line))
        {
            return "[redacted config line]";
        }

        var safe = UserFolder().Replace(line, "$1[user]");
        safe = Peer().Replace(safe, "peer(*)");
        safe = Key().Replace(safe, "[key]");
        safe = Lookup().Replace(safe, "lookup [host]");
        safe = HostName().Replace(safe, "[host]");
        safe = Ipv4().Replace(safe, "[address]");
        return Ipv6Candidate().Replace(safe, match =>
            IPAddress.TryParse(match.Value, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
                ? "[address]"
                : match.Value);
    }

    [GeneratedRegex("PrivateKey|PublicKey|PresharedKey|private_key|public_key|preshared_key", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigSecret();

    [GeneratedRegex(@"([\\/](?:Users|home)[\\/])[^\\/]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserFolder();

    [GeneratedRegex(@"peer\([^)]*\)")]
    private static partial Regex Peer();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/])(?:[A-Za-z0-9+/]{43}=|[0-9a-fA-F]{64})(?![A-Za-z0-9+/=])")]
    private static partial Regex Key();

    [GeneratedRegex(@"\blookup \S+?(?=:?(?:\s|$))")]
    private static partial Regex Lookup();

    // A dotted name ending in letters is a host name, unless it names one of our own files.
    [GeneratedRegex(@"\b(?:[A-Za-z0-9-]+\.)+(?!(?:conf|go|exe|so|sys|dll)\b)[A-Za-z]{2,}\b")]
    private static partial Regex HostName();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}")]
    private static partial Regex Ipv6Candidate();
}
