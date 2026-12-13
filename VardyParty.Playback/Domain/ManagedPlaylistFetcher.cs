using System.Diagnostics;

namespace VardyParty.Playback;

public sealed record ManagedFetchRequest(string Method, Uri Uri, IReadOnlyList<KeyValuePair<string, string>> Headers);

public sealed record ManagedFetchResponse(int Status, string? ContentType, byte[] Body);

/// <summary>
/// Answers an engine's own playlist requests (variant and audio playlists it fetches while it
/// builds a source) with the managed Media client, so they take the same road as every other
/// stream request: the VPN while it is connected, the shared cookie jar, the dual-stack/DoH
/// handler. Engine-neutral: a platform adapter turns its request/response types into these.
/// <para>
/// Fail closed: an error is raised to the engine, never retried through another stack.
/// Logs host + short hash and a status only (see <see cref="AttachLogMessages"/>).
/// </para>
/// <para>
/// A playlist is kilobytes, so a body over <see cref="DefaultMaxBodyBytes"/> is refused (fail
/// closed, like any other error) rather than buffered whole: a variant URL that answers with a
/// media file or an endless stream cannot grow memory. <c>Accept-Encoding</c> is not forwarded:
/// the managed handler negotiates (and decompresses) gzip/deflate itself, so an engine that asks
/// for an encoding the handler cannot decode is never handed compressed bytes labelled as plain.
/// </para>
/// </summary>
public sealed class ManagedPlaylistFetcher
{
    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Cookie", "Content-Length", "Connection", "Transfer-Encoding", "Accept-Encoding"
    };

    /// <summary>A playlist body larger than this is refused. 4 MiB is far above any real HLS playlist.</summary>
    public const int DefaultMaxBodyBytes = 4 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly Action<HttpRequestMessage>? _applyRowHeaders;
    private readonly Action<string>? _log;
    private readonly AttachLogContext _context;
    private readonly int _maxBodyBytes;
    private int _served;
    private int _failed;

    public ManagedPlaylistFetcher(
        HttpClient http,
        Action<HttpRequestMessage>? applyRowHeaders = null,
        Action<string>? log = null,
        AttachLogContext? context = null,
        int maxBodyBytes = DefaultMaxBodyBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _applyRowHeaders = applyRowHeaders;
        _log = log;
        _context = context ?? AttachLogContext.Unknown(0);
        _maxBodyBytes = maxBodyBytes;
    }

    public int Served => Volatile.Read(ref _served);

    public int Failed => Volatile.Read(ref _failed);

    public async Task<ManagedFetchResponse> SendAsync(ManagedFetchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        try
        {
            if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("Only GET and HEAD playlist requests are routed.");
            }

            using var message = new HttpRequestMessage(new HttpMethod(request.Method.ToUpperInvariant()), request.Uri);
            _applyRowHeaders?.Invoke(message);
            foreach (var (name, value) in request.Headers)
            {
                if (NotForwarded.Contains(name) || message.Headers.Contains(name))
                    continue;
                message.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await _http
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            var body = await ReadBoundedAsync(response.Content, _maxBodyBytes, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _served);
            Emit(AttachLogMessages.ManagedFetch(_context, request.Uri, (int)response.StatusCode, clock.ElapsedMilliseconds));
            return new ManagedFetchResponse((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), body);
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref _failed);
            Emit(AttachLogMessages.ManagedFetchFailed(_context, request.Uri, error.GetType().Name, clock.ElapsedMilliseconds));
            throw;
        }
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes; one more byte (or a longer declared length) is an error.</summary>
    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > limit)
            throw new InvalidDataException($"Playlist body is larger than {limit} bytes.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new InvalidDataException($"Playlist body is larger than {limit} bytes.");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private void Emit(string message)
    {
        try { _log?.Invoke(message); }
        catch { /* logging never fails a fetch */ }
    }
}
