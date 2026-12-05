namespace VardyParty.Kernel;

public class PlayerOverlayInfo
{
    public int Index { get; init; }
    public int Total { get; init; }
    public string? Channel { get; init; }
    /// <summary>Catalog source badge, e.g. V1 or V2. Distinct from <see cref="Channel"/> (stream name).</summary>
    public string? SourceLabel { get; init; }
    public int? BitrateKbps { get; init; }
    public string? Resolution { get; init; }
    /// <summary>
    /// Height/size parsed from a media segment bitstream during the client
    /// health check. Distinct from <see cref="Resolution"/>, which is the
    /// player-measured picture size of the stream currently on screen.
    /// </summary>
    public string? ProbedResolution { get; init; }
    public double? FrameRate { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public string? AspectRatio { get; init; }
    public int? BufferPercent { get; init; }
    public string? M3u8Url { get; init; }
    public string? RefererUrl { get; init; }
    public string? Title { get; init; }
    /// <summary>Whether client traffic is routed through the WireGuard exit. Null when unknown.</summary>
    public bool? VpnEnabled { get; init; }
    /// <summary>Exit location from the geo probe, e.g. <c>Marseille, France</c>; null until a probe lands.</summary>
    public string? Location { get; init; }
    /// <summary>VPN provider device name from the profile, e.g. <c>Good Eel</c>; null when unknown.</summary>
    public string? VpnDevice { get; init; }
    /// <summary>VPN exit relay and place, e.g. <c>fr-mrs-wg-001 · Marseille, France</c>; null when unknown.</summary>
    public string? VpnExit { get; init; }
}
