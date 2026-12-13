using System.Diagnostics;
using System.Net;

namespace VardyParty.Playback;

/// <summary>
/// The create half of an attach, engine-neutral: fetch the master playlist through the managed
/// client, seed the engine's cookie store from what that fetch collected, then build the engine
/// source, all under one hard budget (<see cref="BoundedAdaptiveSourceCreate"/>). The platform
/// adapter supplies the three engine-specific pieces and keeps its own lock, UI and
/// <c>MediaPlayer</c> work; nothing here can leave that lock held.
/// <para>
/// Logs (via <paramref name="log"/>, wording in <see cref="AttachLogMessages"/>): create start,
/// the cookie-seed counts, create end with outcome and elapsed time, and a warning on timeout.
/// Never a URL, a query, a cookie name or a value.
/// </para>
/// </summary>
public sealed class PlaylistAttachPipeline<TSource>
{
    private readonly IPlaylistCookieStore? _cookieStore;
    private readonly Func<Uri, IEnumerable<Cookie>?>? _jarCookies;
    private readonly TimeSpan _timeout;
    private readonly Action<TSource>? _disposeLate;
    private readonly Action<AttachLogLevel, string>? _log;
    private readonly TimeSpan? _pollInterval;
    private readonly AttachLogContext _context;

    public PlaylistAttachPipeline(
        IPlaylistCookieStore? cookieStore,
        Func<Uri, IEnumerable<Cookie>?>? jarCookies,
        TimeSpan timeout,
        Action<TSource>? disposeLate = null,
        Action<AttachLogLevel, string>? log = null,
        TimeSpan? pollInterval = null,
        AttachLogContext? context = null)
    {
        _cookieStore = cookieStore;
        _jarCookies = jarCookies;
        _timeout = timeout;
        _disposeLate = disposeLate;
        _log = log;
        _pollInterval = pollInterval;
        _context = context ?? AttachLogContext.Unknown(0);
    }

    /// <param name="fetchManifest">Fetches (and transforms) the master playlist bytes.</param>
    /// <param name="createSource">Builds the engine source from those bytes. Must honour the token.</param>
    public async Task<AdaptiveSourceCreateOutcome<TSource>> CreateAsync(
        Uri manifestUri,
        IReadOnlyDictionary<string, string>? rowHeaders,
        Func<CancellationToken, Task<byte[]>> fetchManifest,
        Func<byte[], CancellationToken, Task<TSource>> createSource,
        CancellationToken cancellationToken,
        Func<bool>? isStale = null)
    {
        ArgumentNullException.ThrowIfNull(manifestUri);
        ArgumentNullException.ThrowIfNull(fetchManifest);
        ArgumentNullException.ThrowIfNull(createSource);

        var clock = Stopwatch.StartNew();
        Emit(AttachLogLevel.Information, AttachLogMessages.CreateStart(_context, manifestUri));

        var outcome = await BoundedAdaptiveSourceCreate.RunAsync(
            async token =>
            {
                var manifest = await fetchManifest(token).ConfigureAwait(false);
                SeedCookies(manifestUri, rowHeaders);
                return await createSource(manifest, token).ConfigureAwait(false);
            },
            _timeout,
            cancellationToken,
            isStale,
            _disposeLate,
            _pollInterval).ConfigureAwait(false);

        var elapsed = clock.ElapsedMilliseconds;
        switch (outcome.Status)
        {
            case AdaptiveSourceCreateStatus.TimedOut:
                Emit(AttachLogLevel.Warning, AttachLogMessages.CreateTimedOut(_context, manifestUri, elapsed));
                break;
            case AdaptiveSourceCreateStatus.Cancelled when isStale?.Invoke() == true:
                Emit(AttachLogLevel.Information, AttachLogMessages.CreateAbandoned(_context, manifestUri, elapsed));
                break;
        }

        Emit(AttachLogLevel.Information, AttachLogMessages.CreateEnd(_context, manifestUri, Describe(outcome), elapsed));
        return outcome;
    }

    /// <summary>ok, ManifestParseFailure, timeout, cancelled, or the exception type name (never its message).</summary>
    public static string Describe(AdaptiveSourceCreateOutcome<TSource> outcome)
        => outcome.Status switch
        {
            AdaptiveSourceCreateStatus.Created => "ok",
            AdaptiveSourceCreateStatus.TimedOut => "timeout",
            AdaptiveSourceCreateStatus.Cancelled => "cancelled",
            _ => PlaybackPolicy.IsManifestCreationFailure(outcome.Error?.Message)
                ? "ManifestParseFailure"
                : DescribeError(outcome.Error)
        };

    /// <summary>Exception type, plus the HTTP status for an HTTP failure (never the message, which can carry a URL).</summary>
    private static string DescribeError(Exception? error)
    {
        if (error is null)
            return "error";
        if (error is HttpRequestException { StatusCode: { } status })
            return $"{nameof(HttpRequestException)}({(int)status})";
        return error.GetType().Name;
    }

    private void SeedCookies(Uri manifestUri, IReadOnlyDictionary<string, string>? rowHeaders)
    {
        if (_cookieStore is null)
            return;

        try
        {
            var jarCookies = _jarCookies?.Invoke(manifestUri)?.ToList();
            var fromRowHeader = rowHeaders is null
                ? 0
                : rowHeaders
                    .Where(h => h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    .Sum(h => PlaybackCookieSeeds.ParseCookieHeader(h.Value).Count());
            var result = PlaylistCookieSeeder.Seed(manifestUri, rowHeaders, jarCookies, _cookieStore);
            if (result.Total > 0)
            {
                Emit(
                    AttachLogLevel.Information,
                    AttachLogMessages.Seeded(manifestUri, result.Seeded, result.Failed, jarCookies?.Count ?? 0, fromRowHeader));
            }
        }
        catch
        {
            // Best effort: a host without cookie gating never needed this, and a throwing
            // jar or store must not fail the attach.
        }
    }

    private void Emit(AttachLogLevel level, string message)
    {
        try { _log?.Invoke(level, message); }
        catch { /* logging must never fail an attach */ }
    }
}
