namespace VardyParty.Kernel;

/// <summary>
/// The catalog row a stream came from: its page and the chip on it. LocalService is asked for
/// a playlist by these two, so two answers for them are the same stream, whatever address each
/// playlist has (docs/STREAM_PLAYBACK_RULES.md "Healthy pool dedup"). The one rule for "same page
/// and chip" row: the pool uses it, and so does the sweep when it checks whether the pool already
/// has an answer. Which pages the sweep asks again, and which rows a page verdict covers, group by
/// the page without its query (StreamHealthIdentity.NormalizeStreamUrl).
/// </summary>
public static class CatalogRowIdentity
{
    /// <summary>
    /// The same page URL (query kept, so two matches on one script stay apart; fragment dropped)
    /// and the same chip: <see cref="Stream.PlayerStream"/>, else <see cref="Stream.Channel"/>
    /// unless that is only a source badge. A row with no page URL matches nothing.
    /// </summary>
    public static bool Same(Stream? first, Stream? second) =>
        Key(first) is { } key && string.Equals(key, Key(second), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The page and chip of <paramref name="row"/> as one value, to be compared ignoring case;
    /// null for a row with no page URL.
    /// </summary>
    public static string? Key(Stream? row) =>
        row is null || string.IsNullOrWhiteSpace(row.Url) ? null : $"{Page(row.Url)}\n{Chip(row)}";

    private static string Page(string url)
    {
        var trimmed = url.Trim();
        return HlsUriResolver.TryCreateExplicitAbsolute(trimmed, out var uri)
            ? uri.GetLeftPart(UriPartial.Query)
            : trimmed.Split('#', 2)[0];
    }

    private static string Chip(Stream stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.PlayerStream))
            return stream.PlayerStream.Trim();

        var channel = stream.Channel?.Trim() ?? string.Empty;
        return IsSourceBadge(channel) ? string.Empty : channel;
    }

    private static bool IsSourceBadge(string label) =>
        string.Equals(label, "V2", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "V1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "MP", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "FB", StringComparison.OrdinalIgnoreCase);
}
