namespace VardyParty.Streaming;

/// <summary>What LocalService last said an open <c>/v2</c> request is doing.</summary>
public enum V2PendingPhase
{
    /// <summary>Nothing said, e.g. an older LocalService that sends no progress lines.</summary>
    Unknown,

    /// <summary>Waiting for another request to finish.</summary>
    Queued,

    Resolving
}

/// <summary>
/// One NDJSON line from a streaming <c>POST /mp</c>.
/// </summary>
public sealed class V2PlayEvent
{
    public const string TypeCaptchaCleared = "captcha-cleared";

    /// <summary>
    /// "Still alive" line LocalService sends every 10s of silence when asked
    /// (<see cref="V2Ndjson.ProgressHeaderName"/>). Never an answer.
    /// </summary>
    public const string TypeProgress = "progress";
    public const string PhaseQueued = "queued";
    public const string PhaseResolving = "resolving";

    /// <summary>LocalService's own limit on a <c>/v2</c> request ran out (with status 504): slow, not broken.</summary>
    public const string ReasonTimeLimit = "time-limit";

    public const string ReasonCaptchaUnsolved = "captcha-unsolved";
    public const string ReasonCaptchaRunCap = "captcha-run-cap";
    public const string ReasonNoPlayer = "no-player";

    public string Type { get; set; } = "";

    public int? StatusCode { get; set; }

    /// <summary>Machine-readable fail-fast code from LocalService when <see cref="Type"/> is error.</summary>
    public string? Reason { get; set; }

    public List<string>? Streams { get; set; }

    public string? SelectedStream { get; set; }

    public string? Label { get; set; }

    public string? Url { get; set; }

    public Dictionary<string, string>? RequestHeaders { get; set; }

    public List<string>? RewrittenSegments { get; set; }

    public string? Error { get; set; }

    /// <summary><see cref="PhaseQueued"/> or <see cref="PhaseResolving"/> on a progress line.</summary>
    public string? Phase { get; set; }

    public bool IsTimeLimit => Type == "error" && StatusCode == 504 && Reason == ReasonTimeLimit;
}
