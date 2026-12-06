using System.Text.Json.Serialization;

namespace VardyParty.Kernel;

public class M3U8Response
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("requestHeaders")]
    public Dictionary<string, string>? RequestHeaders { get; set; }

    [JsonPropertyName("timings")]
    public M3U8Timings? Timings { get; set; }

    /// <summary>
    /// Media URLs the MP player actually fetched (rewritten hosts / decoy extensions).
    /// Playlist-relative segments are not playable from HttpClient.
    /// </summary>
    [JsonPropertyName("rewrittenSegments")]
    public List<string>? RewrittenSegments { get; set; }

    [JsonPropertyName("selectedStream")]
    public string? SelectedStream { get; set; }

    [JsonPropertyName("streams")]
    public List<string>? Streams { get; set; }

    /// <summary>
    /// Set by the client (never read from the wire) when LocalService loaded the page
    /// cleanly and reported that it has no player and no stream chips
    /// (<c>reason: "no-player"</c> on <c>POST /mp</c>). That is a verdict about the page,
    /// not a transient miss, so the live sweeps stop re-asking it for the session
    /// (docs/STREAM_PLAYBACK_RULES.md, "Confirmed-empty <c>/mp</c> pages").
    /// </summary>
    [JsonIgnore]
    public bool ConfirmedEmpty { get; private init; }

    /// <summary>An empty response for a page LocalService confirmed has no player and no chips.</summary>
    public static M3U8Response ForConfirmedEmptyPage() => new() { ConfirmedEmpty = true };
}