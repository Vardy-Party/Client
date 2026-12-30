namespace VardyParty.Kernel;

/// <summary>
/// The catalog row a stream came from: its page and the chip on it. LocalService is asked for
/// a playlist by these two, so two answers for them are the same stream, whatever address each
/// playlist has (docs/STREAM_PLAYBACK_RULES.md "Healthy pool dedup").
/// </summary>
public static class CatalogRowIdentity
{
    /// <summary>
    /// The same page URL (query included, so two matches on one script stay apart) and the same
    /// chip: <see cref="Stream.PlayerStream"/>, else <see cref="Stream.Channel"/>. A row with no
    /// page URL matches nothing.
    /// </summary>
    public static bool Same(Stream? first, Stream? second)
    {
        if (first is null || second is null
            || string.IsNullOrWhiteSpace(first.Url) || string.IsNullOrWhiteSpace(second.Url))
        {
            return false;
        }

        return string.Equals(first.Url.Trim(), second.Url.Trim(), StringComparison.OrdinalIgnoreCase)
               && string.Equals(Chip(first), Chip(second), StringComparison.OrdinalIgnoreCase);
    }

    private static string Chip(Stream stream) =>
        !string.IsNullOrWhiteSpace(stream.PlayerStream)
            ? stream.PlayerStream.Trim()
            : stream.Channel?.Trim() ?? string.Empty;
}
