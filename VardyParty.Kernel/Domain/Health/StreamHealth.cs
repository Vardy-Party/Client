namespace VardyParty.Kernel;

public class StreamHealth
{
    public StreamHealthStatus Status { get; set; }
    public string Url { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public long CheckDurationMs { get; set; }

    // Stream metadata extracted from EXT-X-STREAM-INF tags
    /// <summary>
    /// Resolution of the stream (e.g., "1920x1080", "1280x720", etc.)
    /// Extracted from RESOLUTION attribute in m3u8 manifest
    /// </summary>
    public string? Resolution { get; set; }

    /// <summary>
    /// Frame rate in frames per second (e.g., 25, 30, 60)
    /// Extracted from FRAME-RATE attribute in m3u8 manifest
    /// Stored as integer for easier sorting and comparison
    /// </summary>
    public int? FrameRate { get; set; }

    /// <summary>
    /// Bitrate in kilobits per second (kbps)
    /// Extracted from BANDWIDTH attribute in m3u8 manifest (divided by 1000)
    /// Stored as integer for easier sorting and comparison
    /// </summary>
    public int? Bitrate { get; set; }
    /// <summary>
    /// Video codec identifier (e.g., avc1.640028)
    /// Parsed from CODECS attribute in EXT-X-STREAM-INF or from media segments.
    /// </summary>
    public string? VideoCodec { get; set; }

    /// <summary>
    /// Audio codec identifier (e.g., mp4a.40.2)
    /// Parsed from CODECS attribute in EXT-X-STREAM-INF or from media segments.
    /// </summary>
    public string? AudioCodec { get; set; }

    /// <summary>
    /// Picture size parsed from a media segment or init bitstream (SPS),
    /// never from playlist RESOLUTION metadata. Null until the health check
    /// has seen enough bytes, or if the stream is encrypted / unreadable.
    /// </summary>
    public int? ProbedVideoWidth { get; set; }

    /// <summary>Vertical size companion to <see cref="ProbedVideoWidth"/>.</summary>
    public int? ProbedVideoHeight { get; set; }

    /// <summary>
    /// Completes when the non-blocking bitstream size probe has finished
    /// (parsed, skipped, or failed). Already completed when the size was
    /// read from bytes the health check already had, or no probe was started.
    /// </summary>
    public Task WhenBitstreamSizeProbed { get; set; } = Task.CompletedTask;

    /// <summary>
    /// kbps worked out from the probed segment's size and EXTINF duration, when the size
    /// probe's own response told both. Never costs a download of its own.
    /// </summary>
    public int? EstimatedBitrate { get; set; }

    /// <summary><c>1920x1080</c> when both probed dimensions are known.</summary>
    public string? GetProbedResolution()
    {
        if (ProbedVideoWidth is > 0 && ProbedVideoHeight is > 0)
            return $"{ProbedVideoWidth}x{ProbedVideoHeight}";
        return ProbedVideoHeight is > 0 ? $"{ProbedVideoHeight}p" : null;
    }

    /// <summary>
    /// What the passing media playlist looked like (segment names, 90 kHz numbers,
    /// PROGRAM-DATE-TIME, target duration, when it was read). Only set when the check
    /// passed. <see cref="MirrorProofPolicy"/> uses it to prove two URLs are one stream.
    /// </summary>
    public MirrorEvidence? MirrorEvidence { get; set; }

    /// <summary>
    /// Human-readable quality string for UI display (e.g., "1080p 60fps 5000kbps")
    /// Derived from Resolution, FrameRate, and Bitrate
    /// </summary>
    /// <param name="includeBitrate">
    /// False for anything shown in the player UI (bitrate is never displayed; it only
    /// feeds health metrics). Logs and tools keep it.
    /// </param>
    public string GetQualityLabel(bool includeBitrate = true)
    {
        var parts = new List<string>();

        if (!string.IsNullOrEmpty(Resolution))
        {
            // Extract height from resolution like "1920x1080" -> "1080p"
            var resolutionParts = Resolution.Split('x');
            if (resolutionParts.Length == 2 && int.TryParse(resolutionParts[1], out var height))
            {
                parts.Add($"{height}p");
            }
            else
            {
                parts.Add(Resolution);
            }
        }

        if (FrameRate.HasValue)
        {
            parts.Add($"{FrameRate}fps");
        }

        if (includeBitrate && Bitrate.HasValue)
        {
            parts.Add($"{Bitrate}kbps");
        }

        return string.Join(" ", parts) ?? "Unknown Quality";
    }
}
