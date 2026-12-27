using System.Net;
using System.Globalization;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;

namespace VardyParty.Streaming;

public class StreamHealthChecker(
    HttpClient httpClient,
    ILogger<StreamHealthChecker> logger,
    IOptions<StreamHealthSettings> streamHealthOptions) : IStreamHealthChecker
{
    private const int MaxRecursionDepth = 3;
    private StreamHealthSettings StreamHealthOptions = streamHealthOptions.Value;

    public Task<StreamHealth> CheckStreamHealthAsync(string m3u8Url, string refererUrl,
        CancellationToken cancellationToken = default) =>
        CheckStreamHealthAsync(m3u8Url, refererUrl, probe: null, cancellationToken);

    public async Task<StreamHealth> CheckStreamHealthAsync(
        string m3u8Url,
        string refererUrl,
        StreamHealthProbe? probe,
        CancellationToken cancellationToken = default)
    {
        using var work = WorkActivity.Begin("health");
        var sw = Stopwatch.StartNew();
        var health = new StreamHealth { Url = m3u8Url, Status = StreamHealthStatus.Unknown };

        try
        {
            logger.LogInformation("[StreamHealthChecker] Checking stream health for {Url} with referer {Referer}",
                m3u8Url, refererUrl);
            // Use a short timeout for the overall check if token doesn't have one, 
            // but rely on caller's token primarily.
            // We'll enforce a specific timeout for the HTTP calls if needed.

            var evidence = new StrongBox<MirrorEvidence?>();
            var bitstream = new BitstreamProbeTarget();
            health.Status = await CheckRecursivelyAsync(m3u8Url, refererUrl, 0, probe, cancellationToken,
                m3u8Url, evidence, bitstream);
            if (health.Status == StreamHealthStatus.Healthy)
                health.MirrorEvidence = evidence.Value;

            // Extract metadata from the manifest if check was successful
            if (health.Status == StreamHealthStatus.Healthy)
            {
                await ExtractMetadataAsync(m3u8Url, refererUrl, health, cancellationToken);
                // Bitstream height is a sidecar: never delay the Healthy verdict
                // (time-to-first-picture) or change the status if the parse fails.
                BeginBitstreamSizeProbe(health, bitstream, refererUrl, probe, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Health check failed for {Url}", m3u8Url);
            health.Status = CdnReachabilityPolicy.ClassifyTransportFailure(ex, cancellationToken)
                            ?? StreamHealthStatus.ManifestUnreachable;
            health.ErrorMessage = ex.Message;
        }
        finally
        {
            sw.Stop();
            health.CheckDurationMs = sw.ElapsedMilliseconds;
        }

        return health;
    }

    private async Task ExtractMetadataAsync(string m3u8Url, string refererUrl, StreamHealth health,
        CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(StreamHealthOptions.ManifestTimeoutSeconds));

            var request = new HttpRequestMessage(HttpMethod.Get, m3u8Url);
            ApplyPlaybackHeaders(request, refererUrl, requestHeaders: null);
            logger.LogInformation("[StreamHealthChecker] ExtractMetadataAsync requesting {Url} with referer {Referer}",
                m3u8Url, refererUrl);

            var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return;

            var content = await response.Content.ReadAsStringAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(content)) return;

            ExtractStreamMetadata(content, health);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to extract metadata for {Url}", m3u8Url);
        }
    }

    private void ExtractStreamMetadata(string manifestContent, StreamHealth health)
    {
        var lines = manifestContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();

            // Look for EXT-X-STREAM-INF tag which contains RESOLUTION, FRAME-RATE, BANDWIDTH
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                // Extract RESOLUTION (e.g., "1920x1080")
                var resolutionMatch = Regex.Match(line, @"RESOLUTION=([^,\s]+)", RegexOptions.IgnoreCase);
                if (resolutionMatch.Success) health.Resolution = resolutionMatch.Groups[1].Value;

                // Extract FRAME-RATE (e.g., "30" or "29.97")
                var frameRateMatch = Regex.Match(line, @"FRAME-RATE=([^,\s]+)", RegexOptions.IgnoreCase);
                if (frameRateMatch.Success && int.TryParse(frameRateMatch.Groups[1].Value, out var fps))
                    health.FrameRate = fps;

                // Extract BANDWIDTH in bits per second, convert to kbps
                var bandwidthMatch = Regex.Match(line, @"BANDWIDTH=([^,\s]+)", RegexOptions.IgnoreCase);
                if (bandwidthMatch.Success && int.TryParse(bandwidthMatch.Groups[1].Value, out var bandwidth))
                    health.Bitrate = bandwidth / 1000; // Convert bps to kbps

                // Extract CODECS attribute (e.g., CODECS="avc1.640028,mp4a.40.2")
                var codecsPrefix = "CODECS=\"";
                var idx = line.IndexOf(codecsPrefix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var start = idx + codecsPrefix.Length;
                    var end = line.IndexOf('\"', start);
                    if (end > start)
                    {
                        var codecsText = line.Substring(start, end - start);
                        var codecs = codecsText.Split(',').Select(s => s.Trim()).ToArray();
                        if (codecs.Length > 0) health.VideoCodec = codecs[0];
                        if (codecs.Length > 1) health.AudioCodec = codecs[1];
                    }
                }

                // We found metadata, no need to continue
                break;
            }
        }
    }

    private async Task<StreamHealthStatus> CheckRecursivelyAsync(
        string url,
        string refererUrl,
        int depth,
        StreamHealthProbe? probe,
        CancellationToken ct,
        string sourceUrl,
        StrongBox<MirrorEvidence?> evidence,
        BitstreamProbeTarget bitstream)
    {
        if (depth > MaxRecursionDepth)
        {
            logger.LogWarning("Max recursion depth reached for {Url}", url);
            return StreamHealthStatus.InvalidManifest;
        }

        string? content;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(StreamHealthOptions.ManifestTimeoutSeconds));

            var fetch = await FetchManifestContentAsync(url, refererUrl, probe, cts.Token);
            if (fetch.Content is null && !string.IsNullOrEmpty(refererUrl))
            {
                logger.LogInformation(
                    "[StreamHealthChecker] Manifest fetch with referer failed for {Url}; retrying without referer",
                    url);
                fetch = await FetchManifestContentAsync(url, refererUrl: null, probe: null, cts.Token);
            }

            if (fetch.Content is null)
            {
                // 404/410 is dead (ManifestNotFound). 403/5xx never proved the
                // playlist is gone: ManifestUnreachable, which is deferred.
                return fetch.StatusCode is int code
                    ? CdnReachabilityPolicy.ClassifyManifestHttpStatus(code) switch
                    {
                        StreamHealthStatus.Healthy => StreamHealthStatus.EmptyManifest,
                        var status => status
                    }
                    : StreamHealthStatus.ManifestUnreachable;
            }

            content = fetch.Content;
        }
        catch (Exception ex)
        {
            // Connect timeout / refused / reset / TLS: CDN unreachable (deferred,
            // rechecked). DNS: HostNotResolved (dead). The caller cancelling is no verdict.
            var status = CdnReachabilityPolicy.ClassifyTransportFailure(ex, ct) ?? StreamHealthStatus.ManifestUnreachable;
            logger.LogWarning(ex, "[StreamHealthChecker] Manifest fetch for {Url} (node {Node}) failed: {Status}", url, CdnReachabilityPolicy.ConnectAddressOf(ex) ?? "unknown", status);
            return status;
        }

        if (string.IsNullOrWhiteSpace(content)) return StreamHealthStatus.EmptyManifest;

        // Identify playlist type
        // Master playlist contains EXT-X-STREAM-INF
        if (content.Contains("#EXT-X-STREAM-INF"))
        {
            var nextUrl = ExtractFirstStreamUrl(content, url);
            if (string.IsNullOrEmpty(nextUrl)) return StreamHealthStatus.InvalidManifest;
            return await CheckRecursivelyAsync(nextUrl, refererUrl, depth + 1, probe, ct, sourceUrl, evidence, bitstream);
        }

        // Media playlist contains EXTINF
        if (content.Contains("#EXTINF"))
        {
            // Mirror evidence is read from the playlist that is about to pass; the caller
            // keeps it only when the status ends up Healthy (docs "Proven mirrors").
            evidence.Value = CaptureMirrorEvidence(content, url, sourceUrl);
            bitstream.Encrypted = PlaylistLooksEncrypted(content);
            bitstream.MapUrl = ExtractMapUrl(content, url);
            var rewritten = probe?.RewrittenSegmentUrls?
                .FirstOrDefault(segment => !string.IsNullOrWhiteSpace(segment));
            if (!string.IsNullOrEmpty(rewritten))
            {
                // Which playlist line it came from is not known; the first duration stands for it.
                var first = EnumerateSegmentUrls(content, url).FirstOrDefault();
                bitstream.SegmentSeconds = first is null ? null : SegmentDuration(content, url, first);
                logger.LogInformation(
                    "[StreamHealthChecker] Probing MP rewritten segment instead of playlist-relative URI: {Url}",
                    rewritten);
                return await CheckSegmentAsync(rewritten, refererUrl, ct, probe, bitstream, skipUrlExtensionCheck: true);
            }
            var segmentUrls = EnumerateSegmentUrls(content, url).ToList();
            if (segmentUrls.Count == 0) return StreamHealthStatus.EmptyManifest;

            var segmentUrl = segmentUrls.FirstOrDefault(HlsMediaSegment.LooksLikeVideoSegment);
            bitstream.SegmentSeconds = SegmentDuration(content, url, segmentUrl ?? segmentUrls[0]);
            if (string.IsNullOrEmpty(segmentUrl))
            {
                // Image-looking URLs (TikTok CDN ~tplv-/.image) are either plain
                // placeholders (reject) or PNG-wrapped MPEG-TS (TIKTIKPX) that every
                // client player unwraps. URL/Content-Type cannot tell them apart, so
                // classify the bytes instead of trusting or rejecting by URL.
                logger.LogInformation(
                    "[StreamHealthChecker] Media playlist lists only image-like segments for {Url}; classifying bytes",
                    url);
                return await ClassifySegmentBytesAsync(segmentUrls[0], refererUrl, ct, probe, bitstream);
            }

            return await CheckSegmentAsync(segmentUrl, refererUrl, ct, probe, bitstream);
        }

        // If it starts with #EXTM3U but has neither stream nor inf, it might be empty or valid but with no segments yet (live)
        if (content.TrimStart().StartsWith("#EXTM3U")) return StreamHealthStatus.EmptyManifest;

        return StreamHealthStatus.InvalidManifest;
    }

    private MirrorEvidence? CaptureMirrorEvidence(string content, string playlistUrl, string sourceUrl)
    {
        try
        {
            return MirrorEvidence.FromMediaPlaylist(content, playlistUrl, sourceUrl, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[StreamHealthChecker] Mirror evidence not captured for {Url}", playlistUrl);
            return null;
        }
    }

    private string? ExtractFirstStreamUrl(string content, string baseUrl)
    {
        // Simple line parser. Find line after #EXT-X-STREAM-INF
        // Or regex
        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].StartsWith("#EXT-X-STREAM-INF"))
                if (i + 1 < lines.Length)
                {
                    var uriLine = lines[i + 1].Trim();
                    if (!uriLine.StartsWith("#")) return ResolveUrl(baseUrl, uriLine);
                }

        return null;
    }

    private static IEnumerable<string> EnumerateSegmentUrls(string content, string baseUrl)
    {
        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXTINF"))
                continue;

            for (var j = i + 1; j < lines.Length; j++)
            {
                var nextLine = lines[j].Trim();
                if (string.IsNullOrEmpty(nextLine)) continue;
                if (nextLine.StartsWith('#')) continue;
                yield return ResolveUrl(baseUrl, nextLine);
                break;
            }
        }
    }

    /// <summary>The EXTINF duration of one segment of a media playlist, or null.</summary>
    private static double? SegmentDuration(string content, string baseUrl, string segmentUrl)
    {
        // Byte ranges: one file holds many segments, so its size says nothing about one of them.
        if (content.Contains("#EXT-X-BYTERANGE", StringComparison.Ordinal))
            return null;

        double? seconds = null;
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line["#EXTINF:".Length..].Split(',')[0];
                seconds = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : null;
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                if (string.Equals(ResolveUrl(baseUrl, line), segmentUrl, StringComparison.Ordinal))
                    return seconds;
                seconds = null;
            }
        }

        return null;
    }

    /// <summary>The whole segment's size as the ranged response states it, or null.</summary>
    private static long? WholeLength(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.PartialContent
            ? response.Content.Headers.ContentRange?.Length
            : response.Content.Headers.ContentLength;

    private static int? Kbps(long? bytes, double? seconds) =>
        bytes is > 0 && seconds is > 0 ? (int)Math.Round(bytes.Value * 8 / seconds.Value / 1000) : null;

    // Root-relative "/seg.ts" parses as file:/// on Android/Linux; the shared
    // resolver only treats explicit http(s) URLs as absolute (same on every platform).
    private static string ResolveUrl(string baseUrl, string relativeUrl) =>
        HlsUriResolver.Resolve(baseUrl, relativeUrl);

    /// <summary>A manifest body, or null with the HTTP status that refused it.</summary>
    private readonly record struct ManifestFetch(string? Content, int? StatusCode);

    private async Task<ManifestFetch> FetchManifestContentAsync(
        string url,
        string? refererUrl,
        StreamHealthProbe? probe,
        CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyPlaybackHeaders(request, refererUrl, probe?.RequestHeaders);
        logger.LogInformation("[StreamHealthChecker] Fetching manifest {Url} with referer {Referer}", url,
            refererUrl ?? "(none)");

        var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Manifest fetch failed: {StatusCode} for {Url}", response.StatusCode, url);
            return new ManifestFetch(null, (int)response.StatusCode);
        }

        var content = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(content)
            ? new ManifestFetch(null, (int)response.StatusCode)
            : new ManifestFetch(content, (int)response.StatusCode);
    }

    private async Task<StreamHealthStatus> CheckSegmentAsync(
        string url,
        string refererUrl,
        CancellationToken ct,
        StreamHealthProbe? probe,
        BitstreamProbeTarget bitstream,
        bool skipUrlExtensionCheck = false)
    {
        bitstream.SegmentUrl ??= url;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(StreamHealthOptions.SegmentTimeoutSeconds));

            if (await ProbeSegmentAsync(HttpMethod.Head, url, refererUrl, cts.Token, probe, skipUrlExtensionCheck))
            {
                return StreamHealthStatus.Healthy;
            }

            // Tokenized CDNs often reject HEAD (403/401/405) while ranged GET succeeds.
            if (await ProbeSegmentAsync(HttpMethod.Get, url, refererUrl, cts.Token, probe, skipUrlExtensionCheck, useRange: true))
            {
                return StreamHealthStatus.Healthy;
            }

            if (skipUrlExtensionCheck
                && await ProbeSegmentAsync(HttpMethod.Get, url, refererUrl, cts.Token, probe, skipUrlExtensionCheck))
            {
                return StreamHealthStatus.Healthy;
            }

        }
        catch (Exception ex)
        {
            // Could not connect (timeout, refused, reset, TLS): CDN unreachable,
            // deferred. DNS: HostNotResolved, dead. Anything else stays dead.
            var status = SegmentFailureStatus(ex, ct);
            logger.LogWarning(ex, "Segment exception for {Url} (node {Node}): {Status}", url, CdnReachabilityPolicy.ConnectAddressOf(ex) ?? "unknown", status);
            return status;
        }

        // Header checks failed (often image/* Content-Type on a PNG-wrapped TS
        // segment). The bytes decide: wrapped TS / TS / fMP4 are playable.
        return await ClassifySegmentBytesAsync(url, refererUrl, ct, probe, bitstream);
    }

    /// <summary>
    /// Ranged GET of the first <see cref="SegmentPayload.ProbeBytes"/> bytes and
    /// <see cref="SegmentPayload.Classify"/>. Only playable kinds are healthy;
    /// plain images, HTML/JSON and unknown bodies are rejected.
    /// </summary>
    private async Task<StreamHealthStatus> ClassifySegmentBytesAsync(
        string url,
        string? refererUrl,
        CancellationToken ct,
        StreamHealthProbe? probe,
        BitstreamProbeTarget bitstream)
    {
        bitstream.SegmentUrl ??= url;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(StreamHealthOptions.SegmentTimeoutSeconds));

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyPlaybackHeaders(request, refererUrl, probe?.RequestHeaders);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, SegmentPayload.ProbeBytes - 1);

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("[StreamHealthChecker] Segment byte probe returned {StatusCode} for {Url}",
                    response.StatusCode, url);
                return StreamHealthStatus.SegmentUnreachable;
            }

            var prefix = await ReadPrefixAsync(response.Content, SegmentPayload.ProbeBytes, cts.Token);
            var kind = SegmentPayload.Classify(prefix);
            if (SegmentPayload.IsPlayable(kind))
            {
                bitstream.Prefix = prefix;
                bitstream.PrefixBitrate = Kbps(WholeLength(response), bitstream.SegmentSeconds);
                logger.LogInformation("[StreamHealthChecker] Segment {Url} classified {Kind} — healthy", url, kind);
                return StreamHealthStatus.Healthy;
            }

            logger.LogWarning(
                "[StreamHealthChecker] Rejecting segment {Url}: bytes classified {Kind} (Content-Type={ContentType})",
                url, kind, response.Content.Headers.ContentType?.MediaType ?? "(none)");
            return StreamHealthStatus.SegmentUnreachable;
        }
        catch (Exception ex)
        {
            var status = SegmentFailureStatus(ex, ct);
            logger.LogWarning(ex, "Segment byte probe exception for {Url} (node {Node}): {Status}", url, CdnReachabilityPolicy.ConnectAddressOf(ex) ?? "unknown", status);
            return status;
        }
    }

    /// <summary>
    /// A segment request that threw. Transport failures are classified by
    /// <see cref="CdnReachabilityPolicy.ClassifyTransportFailure"/>; anything
    /// else (an invalid URI, a bad body) stays <see cref="StreamHealthStatus.SegmentUnreachable"/>.
    /// </summary>
    private static StreamHealthStatus SegmentFailureStatus(Exception ex, CancellationToken ct) =>
        CdnReachabilityPolicy.ClassifyTransportFailure(ex, ct) ?? StreamHealthStatus.SegmentUnreachable;

    private static async Task<byte[]> ReadPrefixAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[maxBytes];
        var total = 0;
        while (total < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct);
            if (read <= 0)
                break;
            total += read;
        }

        return total == maxBytes ? buffer : buffer[..total];
    }

    private async Task<bool> ProbeSegmentAsync(
        HttpMethod method,
        string url,
        string refererUrl,
        CancellationToken ct,
        StreamHealthProbe? probe = null,
        bool skipUrlExtensionCheck = false,
        bool useRange = false)
    {
        var request = new HttpRequestMessage(method, url);
        ApplyPlaybackHeaders(request, refererUrl, probe?.RequestHeaders);
        if (useRange)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

        logger.LogInformation("[StreamHealthChecker] Checking segment {Method} {Url} with referer {Referer}",
            method.Method, url, refererUrl);

        var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogDebug("Segment {Method} probe returned {StatusCode} for {Url}",
                method.Method, response.StatusCode, url);
            return false;
        }

        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!HlsMediaSegment.ContentTypeLooksLikeMedia(contentType) ||
            (!skipUrlExtensionCheck && !HlsMediaSegment.LooksLikeVideoSegment(url)))
        {
            logger.LogWarning(
                "[StreamHealthChecker] Rejecting non-video segment {Url} (Content-Type={ContentType})",
                url, contentType ?? "(none)");
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> PlaybackHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "user-agent",
        "referer",
        "origin",
        "cookie",
        "authorization"
    };

    private static void ApplyPlaybackHeaders(
        HttpRequestMessage request,
        string? refererUrl,
        IReadOnlyDictionary<string, string>? requestHeaders)
    {
        var userAgent = GetHeader(requestHeaders, "user-agent")
                        ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        var referer = HttpReferer.Sanitize(GetHeader(requestHeaders, "referer"), refererUrl);
        if (HlsUriResolver.TryGetHttpUrl(referer, out var refUri))
            request.Headers.Referrer = refUri;

        // LocalService /play captures Cookie (+ Origin / Authorization). ExoPlayer
        // already sends them; health used to drop Cookie and get CDN 403/HTML.
        if (requestHeaders is null)
            return;

        foreach (var pair in requestHeaders)
        {
            if (string.IsNullOrWhiteSpace(pair.Value)
                || !PlaybackHeaderNames.Contains(pair.Key)
                || pair.Key.Equals("user-agent", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("referer", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (pair.Key.Equals("origin", StringComparison.OrdinalIgnoreCase))
            {
                var origin = HttpReferer.Sanitize(pair.Value);
                if (origin is not null)
                    request.Headers.TryAddWithoutValidation("Origin", origin);
                continue;
            }

            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
    }

    private static string? GetHeader(IReadOnlyDictionary<string, string>? headers, string name)
    {
        if (headers is null)
            return null;

        foreach (var pair in headers)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private sealed class BitstreamProbeTarget
    {
        public string? SegmentUrl;
        public string? MapUrl;
        public bool Encrypted;
        public byte[]? Prefix;
        public double? SegmentSeconds;
        public int? PrefixBitrate;
    }

    /// <summary>
    /// Parse SPS height from bytes already in hand, or start a single ranged GET
    /// (init MAP preferred, else one media segment prefix) after the verdict so
    /// time-to-first-picture is unchanged. One GET, no retry; never changes Status.
    /// </summary>
    private void BeginBitstreamSizeProbe(
        StreamHealth health,
        BitstreamProbeTarget target,
        string refererUrl,
        StreamHealthProbe? probe,
        CancellationToken cancellationToken)
    {
        health.EstimatedBitrate = target.PrefixBitrate;
        if (TryApplyBitstreamSize(health, target.Prefix))
        {
            health.WhenBitstreamSizeProbed = Task.CompletedTask;
            return;
        }

        // Prefix already fetched and unreadable — don't hit the same segment
        // again. A distinct init MAP can still be tried.
        if (target.Prefix is { Length: > 0 } && string.IsNullOrEmpty(target.MapUrl))
        {
            health.WhenBitstreamSizeProbed = Task.CompletedTask;
            return;
        }

        if (target.Encrypted
            || (string.IsNullOrEmpty(target.MapUrl) && string.IsNullOrEmpty(target.SegmentUrl)))
        {
            health.WhenBitstreamSizeProbed = Task.CompletedTask;
            return;
        }

        health.WhenBitstreamSizeProbed = ProbeBitstreamSizeAsync(
            health, target, refererUrl, probe, cancellationToken);
    }

    private async Task ProbeBitstreamSizeAsync(
        StreamHealth health,
        BitstreamProbeTarget target,
        string refererUrl,
        StreamHealthProbe? probe,
        CancellationToken cancellationToken)
    {
        try
        {
            // Yield so the Healthy verdict (and first picture) is never held
            // on this GET — SendAsync on some handlers/clients runs sync
            // until the first await.
            await Task.Yield();

            // The init segment is a header, not a length of video: no duration, no bitrate.
            if (await TryProbeBitstreamUrlAsync(health, target.MapUrl, null, refererUrl, probe, cancellationToken)
                    .ConfigureAwait(false))
                return;

            await TryProbeBitstreamUrlAsync(
                    health, target.SegmentUrl, target.SegmentSeconds, refererUrl, probe, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[StreamHealthChecker] Bitstream size probe failed for {Url}", health.Url);
        }
    }

    private async Task<bool> TryProbeBitstreamUrlAsync(
        StreamHealth health,
        string? url,
        double? seconds,
        string refererUrl,
        StreamHealthProbe? probe,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(StreamHealthOptions.SegmentTimeoutSeconds));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyPlaybackHeaders(request, refererUrl, probe?.RequestHeaders);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, SegmentPayload.ProbeBytes - 1);

        using var response = await httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogDebug(
                "[StreamHealthChecker] Bitstream size probe returned {StatusCode} for {Url}",
                response.StatusCode, url);
            return false;
        }

        health.EstimatedBitrate ??= Kbps(WholeLength(response), seconds);
        var prefix = await ReadPrefixAsync(response.Content, SegmentPayload.ProbeBytes, cts.Token)
            .ConfigureAwait(false);
        return TryApplyBitstreamSize(health, prefix);
    }

    private bool TryApplyBitstreamSize(StreamHealth health, byte[]? prefix)
    {
        if (prefix is not { Length: > 0 } || !VideoBitstreamSize.TryRead(prefix, out var size))
            return false;

        health.ProbedVideoWidth = size.Width;
        health.ProbedVideoHeight = size.Height;
        logger.LogInformation(
            "[StreamHealthChecker] Probed bitstream size {Width}x{Height} for {Url}",
            size.Width, size.Height, health.Url);
        return true;
    }

    private static bool PlaylistLooksEncrypted(string content)
    {
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (!line.StartsWith("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Regex.Match(line, @"METHOD=([^,\s]+)", RegexOptions.IgnoreCase);
            if (match.Success
                && !match.Groups[1].Value.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string? ExtractMapUrl(string content, string baseUrl)
    {
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (!line.StartsWith("#EXT-X-MAP", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Regex.Match(line, @"URI=""([^""]+)""", RegexOptions.IgnoreCase);
            if (match.Success)
                return ResolveUrl(baseUrl, match.Groups[1].Value);
        }

        return null;
    }

}
