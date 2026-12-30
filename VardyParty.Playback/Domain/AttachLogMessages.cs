using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Playback;

public enum AttachLogLevel
{
    Information,
    Warning
}

/// <summary>Who an attach belongs to, for logs only. Never carries a URL, a query or a cookie.</summary>
public sealed record AttachLogContext(long SwitchId, string Row, string Chip, int Channel)
{
    public static AttachLogContext Unknown(long switchId) => new(switchId, "(unknown)", string.Empty, 0);
}

/// <summary>
/// The wording of the attach / source-creation / switch-lock log lines, in one place so every
/// platform reads the same and a test can prove none of them leaks a URL, a query string, a cookie
/// name or value, or a token. A playlist is identified by its host plus a short hash:
/// <c>source=host/hash8</c> hashes path and query (changes with every token), <c>feed=hash8</c>
/// hashes the token-free identity (<see cref="StreamUrlNormalizer.M3u8IdentityKey"/>), so two rows
/// on the same feed show the same <c>feed</c> and duplicates are visible without a URL.
/// </summary>
public static class AttachLogMessages
{
    public static string Hash8(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "00000000";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    public static string Source(Uri uri) => $"{uri.Host}/{Hash8(uri.PathAndQuery)}";

    public static string Feed(Uri uri) => Hash8(StreamUrlNormalizer.M3u8IdentityKey(uri.GetLeftPart(UriPartial.Path)));

    private static string Who(AttachLogContext c)
        => $"switch=#{c.SwitchId} channel={c.Channel} row={Clean(c.Row)} chip={Clean(c.Chip)}";

    /// <summary>Row and chip names come from the catalogue; keep them to one short token-free line.</summary>
    private static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var trimmed = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return "(redacted)";
        return trimmed.Length > 48 ? trimmed[..48] : trimmed;
    }

    public static string Attach(AttachLogContext c, Uri uri, bool failed = false)
        => $"Playback attach{(failed ? " failed" : string.Empty)}: channel={c.Channel} row={Clean(c.Row)} chip={Clean(c.Chip)} "
           + $"source={Source(uri)} feed={Feed(uri)} switch=#{c.SwitchId}";

    /// <summary>
    /// Whose attach <paramref name="url"/> is, the same way on every player: the current row if it
    /// holds that address, else the pool row that does, else the current row.
    /// </summary>
    public static AttachLogContext ContextFor(long switchId, IStreamSwitchingService? switching, string url)
    {
        var row = PlaybackRowRequestContext.FindRow(switching, url) ?? switching?.GetCurrentStream();
        var channel = 0;
        var pool = switching?.GetHealthyStreams() ?? [];
        for (var i = 0; i < pool.Count && channel == 0; i++)
        {
            if (ReferenceEquals(pool[i], row))
                channel = i + 1;
        }

        var label = PlaylistReloadRowName.ForRow(row) ?? "(unknown)";
        var chip = string.Equals(label, row?.Stream?.Channel, StringComparison.Ordinal) ? string.Empty : label;
        return new AttachLogContext(switchId, label, chip, channel);
    }

    /// <summary><see cref="Attach"/> for a player that is handed only the playlist address (Android).</summary>
    public static string RowAttach(long switchId, IStreamSwitchingService? switching, string url)
    {
        var context = ContextFor(switchId, switching, url);
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? Attach(context, uri)
            : $"Playback attach: {Who(context)} source=(unparseable)";
    }

    public static string CreateStart(AttachLogContext c, Uri uri)
        => $"AdaptiveSource create start: {Who(c)} source={Source(uri)} feed={Feed(uri)}";

    public static string CreateEnd(AttachLogContext c, Uri uri, string outcome, long elapsedMs)
        => $"AdaptiveSource create end: {Who(c)} source={Source(uri)} outcome={outcome} elapsed={elapsedMs.ToString(CultureInfo.InvariantCulture)}ms";

    /// <summary>
    /// The engine refused to build a source (<paramref name="status"/> is the status enum name, for example
    /// <c>ManifestParseFailure</c>). Replaces logging the manifest URL, which carries the stream's token.
    /// </summary>
    public static string CreateStatus(AttachLogContext c, Uri uri, string status)
        => $"AdaptiveSource create returned {status}: {Who(c)} source={Source(uri)}";

    /// <summary>
    /// <see cref="Source"/> for a URL that may not parse: never echoes the text back. Use where a
    /// log line used to print the whole URL.
    /// </summary>
    public static string SourceOrUnknown(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Source(uri) : "(unparseable)";

    public static string CreateTimedOut(AttachLogContext c, Uri uri, long elapsedMs)
        => $"AdaptiveSource create timed out after {elapsedMs.ToString(CultureInfo.InvariantCulture)}ms (host={uri.Host}, row={Clean(c.Row)}, switch=#{c.SwitchId})";

    public static string CreateAbandoned(AttachLogContext c, Uri uri, long elapsedMs)
        => $"AdaptiveSource create abandoned after {elapsedMs.ToString(CultureInfo.InvariantCulture)}ms: a newer switch took over "
           + $"(host={uri.Host}, row={Clean(c.Row)}, switch=#{c.SwitchId})";

    public static string Seeded(Uri uri, int seeded, int refused, int fromJar, int fromRowHeader)
        => $"Seeded {seeded} playlist cookie(s) for {uri.Host} into the adaptive source cookie store "
           + $"(shared jar={fromJar}, row Cookie header={fromRowHeader}, refused={refused})";

    /// <summary>One entry of a pool snapshot: <c>channel:row@host/hash8</c>.</summary>
    public static string PoolEntry(int channel, string? row, Uri? uri)
        => $"{channel}:{Clean(row)}@{(uri is null ? "?" : Source(uri))}";

    public static string PoolSnapshot(long switchId, int playingChannel, IEnumerable<string> entries)
        => $"Pool at switch #{switchId} (playing channel={playingChannel}): {string.Join(" | ", entries)}";

    public static string Route(AttachLogContext c, AdaptiveSourceRouteDecision decision)
        => $"AdaptiveSource route: {Who(c)} path={(decision.IsManaged ? "managed" : "engine")} reason={decision.Reason}"
           + (decision.IsManaged ? " (playlists via the managed client and VPN; no cookie seeding)" : " (engine stack; cookies seeded from the shared jar)");

    public static string ManagedFetch(AttachLogContext c, Uri uri, int status, long elapsedMs)
        => $"AdaptiveSource managed fetch: switch=#{c.SwitchId} source={Source(uri)} status={status.ToString(CultureInfo.InvariantCulture)} elapsed={elapsedMs.ToString(CultureInfo.InvariantCulture)}ms";

    public static string ManagedFetchFailed(AttachLogContext c, Uri uri, string errorType, long elapsedMs)
        => $"AdaptiveSource managed fetch failed: switch=#{c.SwitchId} source={Source(uri)} error={errorType} elapsed={elapsedMs.ToString(CultureInfo.InvariantCulture)}ms";

    public static string ManagedRouteSummary(AttachLogContext c, int served, int failed)
        => $"AdaptiveSource managed route: switch=#{c.SwitchId} playlist request(s) served={served.ToString(CultureInfo.InvariantCulture)} failed={failed.ToString(CultureInfo.InvariantCulture)}";

    public static string QueuedBehind(AttachLogContext c, long holderSwitchId, string? holderRow, long heldMs)
        => $"Switch queued behind switch #{holderSwitchId} (row={Clean(holderRow)}, held {heldMs.ToString(CultureInfo.InvariantCulture)}ms): "
           + $"waiting switch=#{c.SwitchId} row={Clean(c.Row)}";

    public static string QueuedLong(AttachLogContext c, long holderSwitchId, string? holderRow, long heldMs)
        => $"Switch still queued behind switch #{holderSwitchId} (row={Clean(holderRow)}, held {heldMs.ToString(CultureInfo.InvariantCulture)}ms): "
           + $"waiting switch=#{c.SwitchId} row={Clean(c.Row)}";

    public static string LockReleased(AttachLogContext c, long heldMs)
        => $"Switch lock released by switch #{c.SwitchId} (row={Clean(c.Row)}, held {heldMs.ToString(CultureInfo.InvariantCulture)}ms)";
}
