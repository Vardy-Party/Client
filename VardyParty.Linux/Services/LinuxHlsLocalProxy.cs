using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using VardyParty.Playback;
using VardyParty.Streaming;

namespace VardyParty.Linux.Services;

/// <summary>
/// Loopback HLS front for LibVLC. Playlists and segments are fetched with the
/// DualStack / DoH <see cref="PlaybackHttpClients.Media"/> client; LibVLC only
/// opens <c>http://127.0.0.1:port/...</c>.
/// </summary>
public sealed class LinuxHlsLocalProxy : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger? _logger;
    private readonly IPlaylistReloadRecoveryStrategy _playlistReload;
    private readonly object _playlistStateLock = new();
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private IReadOnlyDictionary<string, string>? _headers;
    private string? _referer;
    private Func<string, string>? _playlistTransform;
    private IReadOnlyList<string>? _rewrittenSegments;
    private Task? _loop;
    private int _port;
    private bool _started;
    private PlaylistReloadSession? _playlistSession;
    private string? _playlistRow;
    private string? _playlistStreamKey;

    private readonly PlayedSegmentMemory _playedSegments;

    /// <param name="playedSegments">
    /// The player's <see cref="PlaybackSessionController.PlayedSegments"/>. Every segment
    /// the proxy serves is recorded there, and each attach's first media playlist drops
    /// the ones already fetched (no-replay rule, shared with Android and Windows).
    /// </param>
    public LinuxHlsLocalProxy(
        HttpClient http,
        ILogger? logger = null,
        IPlaylistReloadRecoveryStrategy? playlistReload = null,
        PlayedSegmentMemory? playedSegments = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _logger = logger;
        _playlistReload = playlistReload ?? PlaylistReloadStrategies.Default;
        _playedSegments = playedSegments ?? new PlayedSegmentMemory();
    }

    private PlaylistReloadSession NewPlaylistSession(string? row) =>
        new(_playlistReload, row) { PlayedSegments = _playedSegments, StreamKey = _playlistStreamKey };

    public int Port => _port;

    public string Prefix => $"http://127.0.0.1:{_port}/u/";

    public bool TryStart()
    {
        if (_started)
            return true;

        try
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _loop = Task.Run(ListenLoopAsync);
            _started = true;
            _logger?.LogInformation("[LinuxHlsProxy] Listening on http://127.0.0.1:{Port}/", _port);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[LinuxHlsProxy] Failed to start loopback listener");
            return false;
        }
    }

    public void SetPlaybackHeaders(IReadOnlyDictionary<string, string>? headers, string? referer)
    {
        _headers = headers;
        _referer = referer;
    }

    public void SetPlaylistTransform(Func<string, string>? transform) =>
        _playlistTransform = transform;

    public void SetRewrittenSegments(IReadOnlyList<string>? urls) =>
        _rewrittenSegments = urls;

    /// <summary>Local playlist URI LibVLC should open (IPv4 loopback, never localhost).</summary>
    public Uri Wrap(string originUrl, string? row = null, string? streamKey = null)
    {
        if (!VardyParty.Kernel.HlsUriResolver.TryGetHttpUrl(originUrl, out var origin))
        {
            throw new ArgumentException("originUrl must be an absolute http(s) URI.", nameof(originUrl));
        }

        lock (_playlistStateLock)
        {
            _playlistRow = string.IsNullOrWhiteSpace(row) ? null : row.Trim();
            _playlistStreamKey = streamKey;
            _playlistSession = NewPlaylistSession(_playlistRow);
        }

        return new Uri(LinuxHlsPlaylistRewriter.ToProxyUrl(origin.AbsoluteUri, Prefix));
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* ignore */ }
        try { _listener.Close(); } catch { /* ignore */ }
        _cts.Dispose();
    }

    private async Task ListenLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        string? target = null;
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "";
            if (!path.StartsWith("/u/", StringComparison.Ordinal)
                || !LinuxHlsPlaylistRewriter.TryDecodeTarget(path[3..], out var decoded))
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            target = decoded;

            if (PlaylistReloadEvaluation.IsPlaylistUrl(target))
            {
                await ServePlaylistWithRecoveryAsync(ctx, target).ConfigureAwait(false);
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            ApplyHeaders(request);
            _logger?.LogDebug("[LinuxHlsProxy] GET {Target}", target);
            using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                _cts.Token).ConfigureAwait(false);

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            await using var upstream = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
            var peek = new byte[16];
            var peeked = await ReadAtLeastAsync(upstream, peek, _cts.Token).ConfigureAwait(false);

            var isPlaylist = mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
                             || mediaType.Contains("m3u8", StringComparison.OrdinalIgnoreCase)
                             || LinuxHlsPlaylistRewriter.LooksLikePlaylist(peek.AsSpan(0, peeked));

            ctx.Response.StatusCode = (int)response.StatusCode;
            if (isPlaylist)
            {
                var rest = await ReadRemainingAsync(upstream, _cts.Token).ConfigureAwait(false);
                var body = new byte[peeked + rest.Length];
                Buffer.BlockCopy(peek, 0, body, 0, peeked);
                Buffer.BlockCopy(rest, 0, body, peeked, rest.Length);
                var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? target;
                // Swap in captured URLs first, then trim: the trim must compare the URLs
                // the segment path records, and the positional swap must not shift.
                var prepared = PrepareForPlayer(body);
                var text = Encoding.UTF8.GetString(DropPlayedSegments(prepared, finalUrl));
                var rewritten = LinuxHlsPlaylistRewriter.Rewrite(text, finalUrl, Prefix);
                var bytes = Encoding.UTF8.GetBytes(rewritten);
                ctx.Response.ContentType = "application/vnd.apple.mpegurl";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                return;
            }

            if (response.IsSuccessStatusCode)
                CurrentPlaylistSession().NoteSegmentFetched(target);

            if (SegmentPayload.IsWrapperContainer(peek.AsSpan(0, peeked)))
            {
                // TikTok-CDN MPEG-TS wrapped in a PNG (TIKTIKPX) or WebP EXIF chunk: LibVLC's demuxer
                // cannot read it. Unwrap via the shared rule; real images pass through
                // unchanged (and fail in LibVLC exactly as before).
                var rest = await ReadRemainingAsync(upstream, _cts.Token).ConfigureAwait(false);
                var png = new byte[peeked + rest.Length];
                Buffer.BlockCopy(peek, 0, png, 0, peeked);
                Buffer.BlockCopy(rest, 0, png, peeked, rest.Length);
                var segment = SegmentPayload.NormalizeForPlayback(png, out var unwrapped);
                if (unwrapped)
                    _logger?.LogInformation("[LinuxHlsProxy] Unwrapped image-wrapped TS ({Bytes} bytes) {Target}", segment.Length, target);
                ctx.Response.ContentType = unwrapped ? SegmentPayload.MpegTsContentType : mediaType;
                ctx.Response.ContentLength64 = segment.Length;
                await ctx.Response.OutputStream.WriteAsync(segment, _cts.Token).ConfigureAwait(false);
                return;
            }

            ctx.Response.ContentType = string.IsNullOrWhiteSpace(mediaType)
                ? "video/MP2T"
                : mediaType;
            if (peeked > 0)
                await ctx.Response.OutputStream.WriteAsync(peek.AsMemory(0, peeked), _cts.Token).ConfigureAwait(false);
            await upstream.CopyToAsync(ctx.Response.OutputStream, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "[LinuxHlsProxy] Request failed for {Target}", target);
            try { ctx.Response.StatusCode = 502; } catch { /* ignore */ }
        }
        finally
        {
            try { ctx.Response.OutputStream.Close(); } catch { /* ignore */ }
            try { ctx.Response.Close(); } catch { /* ignore */ }
        }
    }

    /// <summary>The reload facts of the attach opened by the last <see cref="Wrap"/>.</summary>
    public PlaylistReloadSession CurrentPlaylistSession()
    {
        lock (_playlistStateLock)
            return _playlistSession ??= NewPlaylistSession(_playlistRow);
    }

    private byte[] DropPlayedSegments(byte[] body, string playlistUrl)
    {
        var session = CurrentPlaylistSession();
        var unplayed = session.DropPlayedSegments(body, playlistUrl, out var dropped);
        if (dropped > 0)
            _logger?.LogInformation("[no-replay] row=\"{Row}\" dropped {Dropped} played segments", PlaylistReloadLogging.RowLabel(session.Row), dropped);
        return unplayed;
    }

    private async Task ServePlaylistWithRecoveryAsync(HttpListenerContext ctx, string target)
    {
        PlaylistReloadSession? session;
        string? row;
        lock (_playlistStateLock)
        {
            row = _playlistRow;
            session = _playlistSession ??= NewPlaylistSession(row);
        }

        var request = PlaylistReloadRequest.MidPlay(
            isFirstAttach: !session.FirstPlaylistCompleted,
            session,
            row,
            log: (isInfo, line) =>
            {
                if (isInfo)
                    _logger?.LogInformation("{Line}", line);
                else
                    _logger?.LogDebug("{Line}", line);
            },
            playlistUrl: target,
            prepareServed: PrepareForPlayer);

        var outcome = await PlaylistReloadCoordinator.RunAsync(
            _playlistReload,
            request,
            ct => FetchPlaylistOnceAsync(target, ct),
            _cts.Token).ConfigureAwait(false);

        if (outcome.Kind == PlaylistReloadOutcomeKind.Failed)
        {
            ctx.Response.StatusCode = outcome.StatusCode is >= 400 and <= 599
                ? outcome.StatusCode
                : 502;
            return;
        }

        if (outcome.Kind == PlaylistReloadOutcomeKind.Serve)
            session.NoteServed();

        var text = Encoding.UTF8.GetString(outcome.Body ?? []);
        await WritePlaylistAsync(ctx, text, target).ConfigureAwait(false);
    }

    private async Task<PlaylistReloadFetchResult> FetchPlaylistOnceAsync(string target, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        ApplyHeaders(request);
        _logger?.LogDebug("[LinuxHlsProxy] GET {Target}", target);
        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return PlaylistReloadFetchResult.FromHttp((int)response.StatusCode, body, mediaType);
    }

    private async Task WritePlaylistAsync(HttpListenerContext ctx, string text, string target)
    {
        var rewritten = LinuxHlsPlaylistRewriter.Rewrite(text, target, Prefix);
        var bytes = Encoding.UTF8.GetBytes(rewritten);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/vnd.apple.mpegurl";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// The playlist LibVLC will fetch from, before the no-replay trim: the transport
    /// rewrite, then capture mode's positional swap of decoy segment lines for the
    /// LocalService-captured URLs. Trimming after this compares the captured URLs that
    /// <see cref="PlaylistReloadSession.NoteSegmentFetched"/> records (issue #163).
    /// </summary>
    private byte[] PrepareForPlayer(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        var prepared = text;
        if (_playlistTransform is not null)
        {
            var transformed = _playlistTransform(prepared);
            if (!string.Equals(transformed, prepared, StringComparison.Ordinal))
            {
                _logger?.LogInformation("[LinuxHlsProxy] Applied transport playlist rewrite");
                prepared = transformed;
            }
        }

        var substituted = LinuxHlsPlaylistRewriter.SubstitutePlayableSegments(prepared, _rewrittenSegments);
        if (!string.Equals(substituted, prepared, StringComparison.Ordinal))
        {
            _logger?.LogInformation("[LinuxHlsProxy] Substituted captured rewritten segment URLs");
            prepared = substituted;
        }

        return ReferenceEquals(prepared, text) ? body : Encoding.UTF8.GetBytes(prepared);
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        if (_headers is { Count: > 0 })
        {
            foreach (var pair in _headers)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                    request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }

            return;
        }

        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        if (string.IsNullOrWhiteSpace(_referer) || !Uri.TryCreate(_referer, UriKind.Absolute, out var refererUri))
            return;

        request.Headers.TryAddWithoutValidation("Referer", _referer);
        request.Headers.TryAddWithoutValidation("Origin", $"{refererUri.Scheme}://{refererUri.Authority}");
    }

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
                break;
            read += n;
        }

        return read;
    }

    private static async Task<byte[]> ReadRemainingAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }
}
