namespace VardyParty.Kernel;

public class StreamResolutionProgress
{
    public bool IsResolving { get; set; }
    public string Status { get; set; } = string.Empty;
    public int TotalStreams { get; set; }
    public int StreamsTested { get; set; }
    public int HealthyStreams { get; set; }

    /// <summary>Healthy pages that turned out to be the same stream as one already counted (deduped).</summary>
    public int SameStreamPages { get; set; }
}
