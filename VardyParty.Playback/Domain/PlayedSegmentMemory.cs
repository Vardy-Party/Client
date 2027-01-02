namespace VardyParty.Playback;

/// <summary>
/// Segments this viewing has already fetched (host + path; the signed query is not
/// part of the identity). A newly asked link for the same stream can name another edge
/// host or carry its token in the path, so a segment is also remembered by its file name
/// under the stream it came from (the catalog page and chip, Client#523). Only that stream
/// matches by name, only for a file name with a digit in it, and only in a playlist that gives every segment its own name. Shared by Android, Windows and Linux: each adapter calls
/// <see cref="NoteSegment"/> from its segment download path. The first media playlist
/// served after every attach — including a same-URL reattach, a fresh /play of the
/// same channel and a switch-back — drops everything up to the last segment already fetched
/// (<see cref="PlaylistReloadSession.DropPlayedSegments"/>), so playback resumes at or
/// after the last segment shown and never replays watched video.
/// Owned by <see cref="PlaybackSessionController.PlayedSegments"/> for the player's life.
/// </summary>
public sealed class PlayedSegmentMemory
{
    /// <summary>Most recent segment identities kept (oldest are forgotten first).</summary>
    public const int MaxIds = 500;

    private readonly object _gate = new();
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _nameOrder = new();
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private int _trimOnce;

    public int Count
    {
        get
        {
            lock (_gate)
                return _ids.Count;
        }
    }

    /// <summary>The next media playlist served drops played segments even mid-attach (Android stall re-prepare, playlist redirect).</summary>
    public void ArmTrimOnce() => Interlocked.Exchange(ref _trimOnce, 1);

    internal bool ConsumeTrim() => Interlocked.Exchange(ref _trimOnce, 0) == 1;

    /// <summary>Records a fetched media segment. Playlists (.m3u8) are ignored.</summary>
    /// <param name="url">The segment address.</param>
    /// <param name="streamKey">The stream it belongs to; null matches by host and path only.</param>
    public void NoteSegment(string? url, string? streamKey = null)
    {
        var identity = UnplayedPlaylist.SegmentIdentity(url);
        if (identity.Length == 0
            || identity.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var name = NameIdentity(url, streamKey);
        lock (_gate)
        {
            Remember(_ids, _order, identity);
            if (name is not null)
                Remember(_names, _nameOrder, name);
        }
    }

    public bool WasPlayed(string url, string? streamKey = null)
    {
        var identity = UnplayedPlaylist.SegmentIdentity(url);
        var name = NameIdentity(url, streamKey);
        lock (_gate)
        {
            return (identity.Length > 0 && _ids.Contains(identity))
                   || (name is not null && _names.Contains(name));
        }
    }

    private static void Remember(HashSet<string> set, Queue<string> order, string value)
    {
        if (!set.Add(value))
            return;
        order.Enqueue(value);
        while (order.Count > MaxIds && order.TryDequeue(out var expired))
            set.Remove(expired);
    }

    /// <summary>
    /// The stream and the segment's file name; null without a stream, or for a name with no
    /// digit (one script serving every segment would match everything). A numbered name reused across
    /// directories is caught per playlist (<see cref="UnplayedPlaylist.NamesTellSegmentsApart"/>).
    /// </summary>
    private static string? NameIdentity(string? url, string? streamKey)
    {
        if (string.IsNullOrWhiteSpace(streamKey)
            || !Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var path = uri.AbsolutePath;
        var name = path[(path.LastIndexOf('/') + 1)..];
        var extension = name.LastIndexOf('.');
        var stem = extension < 0 ? name : name[..extension];
        return stem.Any(char.IsAsciiDigit) ? $"{streamKey}\n{name}" : null;
    }
}
