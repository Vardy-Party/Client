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

    /// <summary>
    /// Set by the client (never read from the wire): the VPN route this playlist was minted
    /// under (<c>true</c> through the VPN, <c>false</c> direct, <c>null</c> unknown). Playback
    /// URLs and their segment tokens can be bound to the exit IP, so a row must not reuse one
    /// after the route flips (<see cref="PlaybackUrlReusePolicy.PlanSwitch"/>).
    /// </summary>
    [JsonIgnore]
    public bool? ResolvedUnderVpn { get; set; }

    /// <summary><c>LocalServiceConnection.ExitGeneration</c> when the URL was asked for; null when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ResolvedUnderExit { get; set; }

    /// <summary>An empty response for a page LocalService confirmed has no player and no chips.</summary>
    public static M3U8Response ForConfirmedEmptyPage() => new() { ConfirmedEmpty = true };
}