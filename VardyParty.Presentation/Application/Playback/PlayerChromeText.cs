using System.Text;
using System.Text.RegularExpressions;
using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>
/// Shared in-player chrome copy: stream-count toast and video-info panel.
/// Windows, Android (including TV), and Linux all use these strings so the
/// identity row and detail block stay aligned.
/// </summary>
public static partial class PlayerChromeText
{
    private static readonly Regex ResolutionPair = new(
        @"(\d{3,4})\s*[xX]\s*(\d{3,4})",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex VerticalOnly = new(
        @"^\d{3,4}p$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Switch toast copy — same one-row identity as the video-info panel
    /// (see <see cref="PlayerOverlayFormatter.FormatStreamToast"/>).
    /// </summary>
    public static string FormatStreamCount(
        int index,
        int total,
        string? verticalResolution,
        string? sourceLabel = null,
        string? channelName = null) =>
        PlayerOverlayFormatter.FormatStreamToast(index, total, verticalResolution, sourceLabel, channelName);

    public static string FormatStreamHint(int index, int total) =>
        total > 0 ? $"{index}/{total}" : string.Empty;

    public static string? ExtractVerticalResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return null;
        }

        var match = ResolutionPair.Match(resolution);
        if (match.Success)
        {
            return $"{match.Groups[2].Value}p";
        }

        return VerticalOnly.IsMatch(resolution.Trim()) ? resolution.Trim() : null;
    }

    public static bool IsFacebookSource(string? label) =>
        string.Equals(label, "V1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "FB", StringComparison.OrdinalIgnoreCase);

    public static string StripQuery(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        try
        {
            var uri = new Uri(url);
            var builder = new UriBuilder(uri) { Query = string.Empty };
            return builder.Uri.ToString();
        }
        catch (UriFormatException)
        {
            var idx = url.IndexOf('?', StringComparison.Ordinal);
            return idx >= 0 ? url[..idx] : url;
        }
    }

    private static readonly Regex PlaylistFileName = new(
        @"^(index|playlist|master|main|live|stream|chunklist|manifest|video|hls|variant)([_-]?\d{1,4})?\.(m3u8|m3u|mpd)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string Redacted = "…";

    /// <summary>
    /// What the overlay shows as the stream source. Playlist URLs carry their access token in the
    /// path as well as the query, so only the host and the file name are kept, and the file name only
    /// when it is a well-known playlist name (<c>index.m3u8</c>, <c>master.m3u8</c>, <c>manifest.mpd</c>
    /// and similar): <c>https://host/…/index.m3u8</c>. Any other name is treated as a possible token and
    /// replaced by an ellipsis, and so is anything that is not an absolute http(s) URL.
    /// </summary>
    public static string RedactSourceUrl(string? url)
    {
        var withoutQuery = StripQuery(url);
        if (withoutQuery.Length == 0)
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(withoutQuery, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Redacted;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var origin = $"{uri.Scheme}://{uri.Authority}";
        if (segments.Length == 0)
        {
            return origin;
        }

        var last = segments[^1];
        var fileName = PlaylistFileName.IsMatch(last) ? last : Redacted;
        return segments.Length == 1 ? $"{origin}/{fileName}" : $"{origin}/…/{fileName}";
    }
    public static string? BuildAspectRatio(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return null;
        }

        var match = ResolutionPair.Match(resolution);
        if (!match.Success)
        {
            return null;
        }

        if (!int.TryParse(match.Groups[1].Value, out var width) ||
            !int.TryParse(match.Groups[2].Value, out var height) ||
            width <= 0 ||
            height <= 0)
        {
            return null;
        }

        var divisor = GreatestCommonDivisor(width, height);
        return $"{width / divisor}:{height / divisor}";
    }

    private static int GreatestCommonDivisor(int a, int b) =>
        b == 0 ? a : GreatestCommonDivisor(b, a % b);

    /// <summary>
    /// Quality line from what playback actually measured. A media playlist often has
    /// no <c>#EXT-X-STREAM-INF</c>, so the health record is "Unknown Quality" while
    /// the player already has a picture size. The measured size wins; the playlist
    /// label is used only when nothing was measured. Bitrate lives on its own field
    /// (<see cref="VideoInfoPanelModel.Bitrate"/>), so any bitrate in the playlist label is dropped.
    /// </summary>
    public static string FormatMeasuredQuality(string? measuredResolution, string? playlistQuality)
    {
        var height = ExtractVerticalResolution(measuredResolution);
        if (!string.IsNullOrEmpty(height))
            return height;

        var label = StripBitrate(playlistQuality);
        if (!string.IsNullOrWhiteSpace(label)
            && !label.Equals("Unknown Quality", StringComparison.OrdinalIgnoreCase))
        {
            return label;
        }

        return "Unknown Quality";
    }

    /// <summary>One decimal Mbps, including rates under 1 Mbps (500 kbps is 0.5 Mbps).</summary>
    public static string FormatBitrateMbps(int kbps)
    {
        var tenths = (kbps + 50) / 100;
        return $"{tenths / 10}.{tenths % 10} Mbps";
    }

    /// <summary>Removes bitrate tokens (<c>5000kbps</c>, <c>3.4 Mbps</c>) from a display label.</summary>
    public static string StripBitrate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var stripped = BitrateToken().Replace(text, " ");
        return WhitespaceRun().Replace(stripped, " ").Trim();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b\d+(?:[.,]\d+)?\s*[kKmMgG]?bps\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BitrateToken();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s{2,}")]
    private static partial System.Text.RegularExpressions.Regex WhitespaceRun();

    public static string RefererHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
    }

    public static VideoInfoPanelModel FromPlayback(
        PlayerOverlayInfo? overlay,
        EnrichedStream? current,
        string? playbackState,
        string? title,
        string? sourceUrl,
        string? refererUrl,
        int? bufferPercent = null)
    {
        string? quality = null;
        try
        {
            quality = current?.GetQualityDisplay();
        }
        catch (Exception)
        {
            quality = null;
        }

        // Player-measured size only — never playlist / catalog RESOLUTION.
        var resolution = overlay?.Resolution;
        var probed = overlay?.ProbedResolution ?? current?.Health?.GetProbedResolution();
        double? frameRate = overlay?.FrameRate;
        if (frameRate is null && current?.Health?.FrameRate is { } fps)
        {
            frameRate = fps;
        }

        // Measured bitrate first (the adapters resolve it via MeasuredBitrate), then the row's own.
        var bitrate = overlay?.BitrateKbps ?? current?.Stream?.BitrateKbps ?? current?.Health?.Bitrate;
        quality = FormatMeasuredQuality(resolution, quality);
        var buffer = bufferPercent ?? overlay?.BufferPercent;
        var videoCodec = PlayerOverlayFormatter.MapCodecToFriendlyName(overlay?.VideoCodec)
            ?? PlayerOverlayFormatter.MapCodecToFriendlyName(current?.Health?.VideoCodec);
        var audioCodec = PlayerOverlayFormatter.MapCodecToFriendlyName(overlay?.AudioCodec)
            ?? PlayerOverlayFormatter.MapCodecToFriendlyName(current?.Health?.AudioCodec);

        return new VideoInfoPanelModel
        {
            PlaybackState = string.IsNullOrWhiteSpace(playbackState) ? "unknown" : playbackState,
            StreamIndex = overlay?.Index ?? 0,
            StreamTotal = overlay?.Total ?? 0,
            Channel = PreferChipLabel(overlay?.Channel, current?.Stream),
            SourceLabel = current?.Stream?.CatalogSourceBadgeLabel,
            Quality = quality,
            Resolution = resolution,
            ProbedResolution = probed,
            FrameRate = frameRate.HasValue ? $"{frameRate:0.##} fps" : null,
            AspectRatio = overlay?.AspectRatio ?? BuildAspectRatio(resolution),
            Bitrate = bitrate is > 0 ? FormatBitrateMbps(bitrate.Value) : null,
            VideoCodec = videoCodec,
            AudioCodec = audioCodec,
            // Game title from the host; never substitute the MP chip here.
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Buffer = buffer.HasValue ? $"Buffer {buffer}%" : null,
            VpnEnabled = overlay?.VpnEnabled,
            Location = overlay?.VpnEnabled == true ? overlay.Location : null,
            VpnDevice = overlay?.VpnEnabled == true ? overlay.VpnDevice : null,
            VpnExit = overlay?.VpnEnabled == true ? overlay.VpnExit : null,
            // CLI-RB-03: only while VPN is on.
            VpnMadePlayable = overlay?.VpnEnabled == true && current?.VpnMadePlayable == true,
            SourceUrl = RedactSourceUrl(sourceUrl ?? overlay?.M3u8Url ?? current?.ResolvedM3U8Url),
            RefererHost = RefererHost(refererUrl ?? overlay?.RefererUrl)
        };
    }

    /// <summary>
    /// <c>VPN: On · Good Eel</c> (the provider device name when the profile has
    /// one), <c>VPN: On</c>, or <c>VPN: Off</c>.
    /// </summary>
    /// <summary>Protocol CLI-RB-01: the VPN info line for a stream only the VPN made playable.</summary>
    public const string VpnMadePlayableLine = "VPN made this stream playable";

    public static string FormatVpnLine(VideoInfoPanelModel model)
    {
        if (model.VpnEnabled != true)
            return "VPN: Off";
        return string.IsNullOrWhiteSpace(model.VpnDevice)
            ? "VPN: On"
            : $"VPN: On \u00b7 {model.VpnDevice.Trim()}";
    }

    /// <summary>Status line shared by Android / Windows / Linux video-info panels.</summary>
    public static string FormatStatusLine(VideoInfoPanelModel model, bool whileSwitching = false) =>
        whileSwitching
            ? "Status: Switching"
            : $"Status: {(string.IsNullOrWhiteSpace(model.PlaybackState) ? "unknown" : model.PlaybackState)}";

    /// <summary>Stream index line, or empty when the pool has no healthy streams.</summary>
    public static string FormatStreamIndexLine(VideoInfoPanelModel model) =>
        model.StreamTotal > 0 ? $"Stream: {model.StreamIndex}/{model.StreamTotal}" : string.Empty;

    /// <summary>Max characters for the stream name on the identity row (including ellipsis).</summary>
    public const int StreamNameMaxLength = PlayerOverlayFormatter.StreamNameMaxLength;

    /// <summary>
    /// Compact position for the identity row, e.g. <c>2/9</c>. Empty when the pool has no streams.
    /// </summary>
    public static string FormatStreamIdentityIndex(VideoInfoPanelModel model) =>
        model.StreamTotal > 0 ? $"{model.StreamIndex}/{model.StreamTotal}" : string.Empty;

    /// <summary>Trim and ellipsize a stream/channel name so the identity row stays on one line.</summary>
    public static string? EllipsizeStreamName(string? name, int maxLength = StreamNameMaxLength) =>
        PlayerOverlayFormatter.EllipsizeStreamName(name, maxLength);

    /// <summary>
    /// Vertical resolution for the quality line (e.g. <c>720p</c>), shown beside the bitrate.
    /// Player-measured size is omitted while a switch is in flight so the
    /// previous picture cannot flash. A bitstream-probed height for the
    /// target row may still be shown. Playlist metadata is never used.
    /// </summary>
    public static string? FormatIdentityResolution(string? measured, string? probed, bool whileSwitching = false)
    {
        if (!whileSwitching)
        {
            var label = ExtractVerticalResolution(measured);
            if (!string.IsNullOrEmpty(label))
                return label;
        }

        return ExtractVerticalResolution(probed);
    }

    public static string? FormatIdentityResolution(VideoInfoPanelModel model, bool whileSwitching = false) =>
        FormatIdentityResolution(model.Resolution, model.ProbedResolution, whileSwitching);

    /// <summary>
    /// Text after the index and V1/V2 chip on the video-info identity row, e.g. <c>Fubo US</c>.
    /// The vertical resolution is not on this row; it sits beside the bitrate on
    /// <see cref="FormatQualityLine"/>. Hosts with a visual chip render this beside the badge;
    /// Linux inlines the chip in <see cref="FormatStreamIdentityLine"/>.
    /// </summary>
    public static string FormatStreamIdentitySuffix(VideoInfoPanelModel model, bool whileSwitching = false)
    {
        var name = EllipsizeStreamName(model.Channel) ?? string.Empty;
        // CLI-RB-01/03: the route badge, only while VPN is on (never while switching).
        if (whileSwitching || model.VpnEnabled != true || !model.VpnMadePlayable)
            return name;
        return name.Length == 0 ? RouteBadge : name + " \u00b7 " + RouteBadge;
    }

    /// <summary>Protocol CLI-RB-01: the route badge for a stream only the VPN made playable.</summary>
    public const string RouteBadge = "Needs VPN";

    /// <summary>
    /// Full video-info identity line for text-only hosts (Linux): <c>2/9 · V2 · Fubo US</c>.
    /// Omits the chip and/or the name when they are unknown. No resolution (see
    /// <see cref="FormatQualityLine"/>).
    /// </summary>
    public static string FormatStreamIdentityLine(
        VideoInfoPanelModel model,
        string? sourceLabel = null,
        bool whileSwitching = false)
    {
        if (model.StreamTotal <= 0)
            return string.Empty;

        var line = PlayerOverlayFormatter.FormatStreamIdentityLine(
            model.StreamIndex,
            model.StreamTotal,
            sourceLabel,
            model.Channel);
        return whileSwitching || model.VpnEnabled != true || !model.VpnMadePlayable
            ? line
            : line + " \u00b7 " + RouteBadge;
    }

    /// <summary>
    /// Quality line under the identity row: vertical resolution and bitrate side by side,
    /// e.g. <c>720p · 3.4 Mbps</c>. The height is the settled player-measured size, so it
    /// follows mid-play changes. While switching, only a bitstream-probed height for the
    /// target row is shown (never the previous stream's size or bitrate). With neither
    /// height nor bitrate, falls back to the playlist quality label.
    /// </summary>
    public static string FormatQualityLine(VideoInfoPanelModel model, bool whileSwitching = false)
    {
        var height = FormatIdentityResolution(model, whileSwitching);
        if (whileSwitching)
            return height ?? string.Empty;

        var parts = new List<string>(2);
        if (!string.IsNullOrEmpty(height))
            parts.Add(height);
        if (!string.IsNullOrWhiteSpace(model.Bitrate))
            parts.Add(model.Bitrate.Trim());
        if (parts.Count > 0)
            return string.Join(" · ", parts);

        return StripBitrate(model.Quality);
    }

    /// <summary>
    /// Detail block under quality (Android <c>_resBrView</c>): aspect, buffer,
    /// codecs, source URL, referer. Channel lives on the identity row and resolution and
    /// bitrate on the quality line, so they are omitted here. Empty while switching.
    /// </summary>
    public static string FormatVideoInfoDetail(VideoInfoPanelModel model, bool whileSwitching = false)
    {
        // Drop measured telemetry/URLs until the new stream settles. The identity row
        // already keeps the stream name and badge while switching.
        if (whileSwitching)
            return string.Empty;

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.AspectRatio))
            lines.Add($"Aspect ratio: {model.AspectRatio}");
        // Always keep the Buffer row when known (including "Buffer 0%") so the panel
        // does not reflow when fill drops to empty.
        if (!string.IsNullOrWhiteSpace(model.Buffer))
            lines.Add(model.Buffer);

        if (model.VpnEnabled is not null)
            lines.Add(FormatVpnLine(model));

        if (model.VpnEnabled == true && !string.IsNullOrWhiteSpace(model.VpnExit))
            lines.Add($"Exit: {model.VpnExit.Trim()}");

        if (model.VpnEnabled == true && !string.IsNullOrWhiteSpace(model.Location))
            lines.Add($"Location: {model.Location.Trim()}");

        if (model.VpnEnabled == true && model.VpnMadePlayable)
            lines.Add(VpnMadePlayableLine);

        var codecParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(model.VideoCodec))
            codecParts.Add($"Video: {model.VideoCodec}");
        if (!string.IsNullOrWhiteSpace(model.AudioCodec))
            codecParts.Add($"Audio: {model.AudioCodec}");
        if (codecParts.Count > 0)
            lines.Add(string.Join(" / ", codecParts));

        if (!string.IsNullOrWhiteSpace(model.SourceUrl))
            lines.Add($"Source: {model.SourceUrl}");
        if (!string.IsNullOrWhiteSpace(model.RefererHost))
            lines.Add($"Referer: {model.RefererHost}");

        return string.Join('\n', lines);
    }

    /// <param name="whileSwitching">
    /// When true (Next/Prev/chip in flight), omit measured stream telemetry and URLs so
    /// the video-info overlay does not flash the previous stream's size/m3u8.
    /// Keeps status, the identity row (index, source badge, stream name), and game title.
    /// </param>
    /// <remarks>
    /// Field order matches the Android/Windows multi-line panel (title, status, identity
    /// row, quality remainder, aspect/buffer/codecs/urls). Single-block hosts (Linux) use
    /// this dump, with the V1/V2 chip inlined as text.
    /// </remarks>
    public static string FormatVideoInfo(VideoInfoPanelModel model, bool whileSwitching = false)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(model.Title))
            sb.AppendLine(model.Title);

        sb.AppendLine(FormatStatusLine(model, whileSwitching));

        var identity = FormatStreamIdentityLine(model, model.SourceLabel, whileSwitching);
        if (!string.IsNullOrEmpty(identity))
            sb.AppendLine(identity);

        var quality = FormatQualityLine(model, whileSwitching);
        if (!string.IsNullOrEmpty(quality))
            sb.AppendLine(quality);

        var detail = FormatVideoInfoDetail(model, whileSwitching);
        if (!string.IsNullOrEmpty(detail))
            sb.Append(detail);

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Prefer MP chip / player label over catalog badge placeholders like "V1"/"V2".
    /// </summary>
    private static string? PreferChipLabel(string? overlayChannel, Kernel.Stream? stream)
    {
        var fromStream = PlayerOverlayFormatter.ResolveChipOrChannelLabel(stream);
        if (!string.IsNullOrWhiteSpace(fromStream))
            return fromStream;

        if (string.IsNullOrWhiteSpace(overlayChannel))
            return null;

        var trimmed = overlayChannel.Trim();
        if (string.Equals(trimmed, "V2", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "V1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "MP", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "FB", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }
}

public sealed class VideoInfoPanelModel
{
    public string? PlaybackState { get; init; }
    public int StreamIndex { get; init; }
    public int StreamTotal { get; init; }
    public string? Channel { get; init; }
    public string? SourceLabel { get; init; }
    public string? Quality { get; init; }
    public string? Resolution { get; init; }
    /// <summary>Bitstream-probed size for the target row, e.g. <c>1920x1080</c>.</summary>
    public string? ProbedResolution { get; init; }
    public string? FrameRate { get; init; }
    public string? AspectRatio { get; init; }
    /// <summary>Display bitrate, e.g. <c>3.4 Mbps</c>; null when unknown.</summary>
    public string? Bitrate { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public string? Title { get; init; }
    public string? Buffer { get; init; }
    /// <summary>Whether client traffic runs through the WireGuard exit; null when unknown.</summary>
    public bool? VpnEnabled { get; init; }
    /// <summary>Exit location from the geo probe; null until a probe lands.</summary>
    public string? Location { get; init; }
    /// <summary>VPN provider device name, e.g. <c>Good Eel</c>; only while VPN is on.</summary>
    public string? VpnDevice { get; init; }
    /// <summary>Exit relay and place, e.g. <c>fr-mrs-wg-001 · Marseille, France</c>; only while VPN is on.</summary>
    public string? VpnExit { get; init; }
    /// <summary>CLI-RB-01: this stream played only because of the VPN (VPN-off history); only while VPN is on.</summary>
    public bool VpnMadePlayable { get; init; }
    public string? SourceUrl { get; init; }
    public string? RefererHost { get; init; }
}
