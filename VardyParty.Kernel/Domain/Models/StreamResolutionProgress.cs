namespace VardyParty.Kernel;

public class StreamResolutionProgress
{
    /// <summary>Said while nothing plays and the background asks carry on (Client#414).</summary>
    public const string NothingYetStatus = "No working streams found - still checking";

    public const string ServiceStartingStatus =
        "Local service is starting: its browser is still installing. Try again in a minute.";

    /// <summary>The search has not ended: nothing plays yet and more asks are due or running.</summary>
    public bool StillChecking { get; set; }

    /// <summary>
    /// Seconds until the next ask while <see cref="StillChecking"/> waits; null while it is asking now.
    /// </summary>
    public int? NextCheckInSeconds { get; set; }

    public bool IsResolving { get; set; }
    public string Status { get; set; } = string.Empty;
    public int TotalStreams { get; set; }
    public int StreamsTested { get; set; }
    public int HealthyStreams { get; set; }

    /// <summary>Healthy pages that turned out to be the same stream as one already counted (deduped).</summary>
    public int SameStreamPages { get; set; }
}
