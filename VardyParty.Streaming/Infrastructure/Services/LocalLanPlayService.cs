using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Client-side Local LAN Play Service discovery and resolution.
/// 
/// This service discovers and communicates with a separate VardyParty.LocalService instance
/// running on the local network. It uses UDP broadcast discovery to find the service and then
/// makes HTTP requests to resolve M3U8 stream URLs.
/// 
/// NETWORK ARCHITECTURE:
/// - Each machine must run VardyParty.LocalService (separate application/service) to be discoverable
/// - Clients (phone, TV, PC) use this service to discover the local service on the same LAN
/// - Discovery uses ephemeral UDP sockets (no permanent port bindings)
/// - Discovery only works on local networks; cross-WAN discovery is not supported
/// 
/// CROSS-MACHINE BEHAVIOR:
/// - On the same LAN: Clients broadcast discover the service successfully (if service is running)
/// - On different LANs/Networks: Discovery will fail; VardyParty.LocalService must be installed and running on each machine
/// - The Local Service is NOT automatically installed with the client
/// 
/// FAILURE HANDLING:
/// - Discovery timeouts and failures are logged for troubleshooting
/// - The service falls back gracefully if discovery fails
/// - ILocalLanServiceAvailabilityMonitor provides UI warnings when service is unavailable
/// </summary>
public class LocalLanPlayService(
    HttpClient httpClient,
    IOptions<GamesApiSettings> gamesApiSettings,
    IEnumerable<IPlaybackTransportPlugin> transportPlugins,
    ILogger<LocalLanPlayService> logger,
    IDnsPreferencesStore? dnsPreferences = null,
    IDnsOverHttpsEndpoint? dnsEndpoint = null,
    IRemoteComputePlay? remoteCompute = null,
    LocalServiceConnection? connection = null,
    ResolverRaceThrottle? raceThrottle = null,
    IStreamHealthDataCollectionPreferencesStore? streamHealthDataCollection = null,
    IOptions<APISettings>? apiSettings = null,
    SelectionState? selectionState = null,
    IStreamHealthClientEnvironment? clientEnvironment = null,
    V2HarvestHub? mpHub = null,
    ILocalServiceTrust? localServiceTrust = null,
    ILocalServiceAnnouncementSource? announcements = null) : ILocalLanPlayService, IV2HarvestProbe
{
    /// <summary>Shared <c>/mp</c> lane state (<see cref="V2HarvestHub"/>): one per app, not per instance.</summary>
    private readonly V2HarvestHub _mp = WithTrustBaseline(mpHub ?? new V2HarvestHub(), localServiceTrust);

    private static V2HarvestHub WithTrustBaseline(V2HarvestHub hub, ILocalServiceTrust? trust)
    {
        // The reset count the app started from, set once by the first instance (the state is shared).
        hub.Service.RegisterTrustResetBaseline(trust?.ResetCount ?? 0);
        return hub;
    }

    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromMilliseconds(1200);
    internal static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromSeconds(120);
    /// <summary>
    /// Only throttles UDP probes. Queued work no longer fails during it:
    /// <see cref="ResolveServiceBaseUrlAsync"/> keeps the last good endpoint and
    /// retries discovery (<see cref="DiscoveryRetryDelays"/>) before it reports
    /// the service unavailable.
    /// </summary>
    internal static readonly TimeSpan DiscoveryFailureCacheTtl = TimeSpan.FromSeconds(1);

    /// <summary>The waits between discovery attempts when no endpoint has worked yet.</summary>
    internal static readonly TimeSpan[] DiscoveryRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5)];

    /// <summary>
    /// How many back-to-back connection failures (no HTTP response at all) it
    /// takes before the known-good endpoint is forgotten. Any HTTP response
    /// resets the count. A slow or failed <c>/play</c> never counts.
    /// </summary>
    internal const int ConnectionFailuresBeforeInvalidate = 3;

    /// <summary>
    /// A stream whose <c>/play</c> hit our timeout gets a longer timeout on the
    /// next attempt for this long.
    /// </summary>
    private static readonly TimeSpan SlowStreamMemory = TimeSpan.FromMinutes(10);

    // Never below LocalService's final wait plus a margin (35s + 30s = 65s, see
    // LocalServicePlayBudget). The configured 20s cut the service off while it
    // was still resolving. A larger configured value wins.
    private readonly TimeSpan _m3u8CallTimeout = LocalServicePlayBudget.BaseTimeout(
        gamesApiSettings.Value is { } settings ? TimeSpan.FromSeconds(settings.M3U8CallTimeoutSeconds) : null);

    /// <summary>
    /// Rule 7 early-chip retry delay (Jon, 13 Nov 2026): <c>GamesApi:EarlyChipRetryDelaySeconds</c>,
    /// 10s when unset. Settable for tests.
    /// </summary>
    internal TimeSpan EarlyChipRetryDelay { get; set; } = TimeSpan.FromSeconds(
        gamesApiSettings.Value is { EarlyChipRetryDelaySeconds: >= 0 } retrySettings
            ? retrySettings.EarlyChipRetryDelaySeconds
            : GamesApiSettings.DefaultEarlyChipRetryDelaySeconds);

    private ProbeTimingLog Timing => raceThrottle?.Timing ?? ProbeTimingLog.Detached;

    /// <summary>
    /// The endpoint cache is the app's, not this instance's (<see cref="SharedLocalServiceState"/>): every
    /// instance resolves through, and forgets, the same learned endpoint.
    /// </summary>
    private LocalServiceEndpointCache _endpoints => _mp.Service.Endpoints;

    internal LocalServiceEndpointCache EndpointsForTests => _endpoints;

    /// <summary>Test seam for the credential-free TLS handshake used to learn the certificate.</summary>
    internal LocalServiceEndpointPolicy.CertificateProbe ProbeCertificate { get; set; } =
        (host, port, cancellationToken) => LocalServiceTls.ProbeCertificateAsync(
            host,
            port,
            ex => logger.LogWarning(
                "[LocalLanPlay] TLS handshake with {Host}:{Port} failed: {Error}",
                host,
                port,
                DescribeProbeFailure(ex)),
            cancellationToken);

    internal static string DescribeProbeFailure(Exception ex)
    {
        var parts = new List<string>();
        for (var current = ex; current is not null && parts.Count < 5; current = current.InnerException)
        {
            parts.Add(current.GetType().Name + ": " + current.Message);
        }

        return string.Join(" -> ", parts);
    }

    /// <summary>Test seam for the discovery retry waits.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    private readonly object _resolveGate = new();
    private readonly Dictionary<string, SharedResolve> _resolveFlights = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _slowStreams = new(StringComparer.Ordinal);
    private int _consecutiveConnectionFailures;

    internal int ConsecutiveConnectionFailuresForTests => Volatile.Read(ref _consecutiveConnectionFailures);

    /// <summary>
    /// Test seam so a failed /play can invalidate discovery without a real UDP probe.
    /// </summary>
    internal Func<CancellationToken, Task<string?>>? DiscoverOverrideForTests { get; set; }
    private string[] _cachedCapabilities = [];
    private DateTimeOffset _capabilitiesCachedAt = DateTimeOffset.MinValue;
    private string? _cachedServiceVersion;
    private object _mpHarvestGate => _mp.Gate;
    private V2HarvestSession? _mpHarvest { get => _mp.Harvest; set => _mp.Harvest = value; }
    private string? _mpHarvestPage { get => _mp.Page; set => _mp.Page = value; }
    private TaskCompletionSource _mpHarvestStarted { get => _mp.Started; set => _mp.Started = value; }

    /// <summary>
    /// Owns the running harvest's lifetime (not any one caller's token): cancelled only
    /// when every caller and resolver run that wanted the page has been cancelled.
    /// </summary>
    private CancellationTokenSource? _mpHarvestCts { get => _mp.Cts; set => _mp.Cts = value; }

    /// <summary>
    /// Who still wants each MP page: <see cref="CallV2EndpointAsync"/> callers while they
    /// wait, and resolver runs (<see cref="WantV2Page"/>) until they end. Guarded by
    /// <see cref="_mpHarvestGate"/>.
    /// </summary>
    private Dictionary<string, int> _mpWants => _mp.Wants;

    /// <summary>
    /// LocalService runs one <c>POST /mp</c> at a time. Held from the POST until that
    /// harvest ends (not until its seed returns), so the MP lane stays single-flight
    /// at LocalService after the seed hands its chips to the resolver (rule 3, rule 5).
    /// The harvest also holds one <see cref="ResolverRaceThrottle"/> slot, but only
    /// until LocalService lists the page's chips (rule 2).
    /// </summary>
    private SemaphoreSlim _mpPostGate => _mp.PostGate;

    /// <summary>Test seam: clock for the <c>/v2</c> harvest (seed deadline, our harvest timeout).</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>
    /// After <c>/v2 rejected: V2/MP scrape disabled</c>, MP rows on that
    /// service are answered from memory for this long (no POST), as
    /// <see cref="LocalServiceUnavailableReason.V2Disabled"/>. The client never
    /// tries to switch V2/MP back on.
    /// </summary>
    internal static readonly TimeSpan V2DisabledMemory = TimeSpan.FromSeconds(60);

    private readonly object _mpDisabledGate = new();
    private string? _mpDisabledBaseUrl;
    private DateTimeOffset _mpDisabledAt;

    /// <summary>Test seam: clock for <see cref="V2DisabledMemory"/>.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = static () => DateTimeOffset.UtcNow;

    public HttpStatusCode? LastHealthStatus { get; private set; }

    public string? DiscoveredServiceVersion => _cachedServiceVersion;

    public async Task<bool> SupportsPlayStreamQueryAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        return SupportsPlayStreamQuery(_cachedCapabilities);
    }

    public async Task<bool> SupportsComputeHostAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        if (HasComputeHostCapability(_cachedCapabilities))
            return true;

        var baseUrl = await ResolveServiceBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;

        return await ProbeComputeHostStatusAsync(baseUrl, cancellationToken);
    }

    public async Task<string?> GetDiscoveredServiceVersionAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(_cachedServiceVersion))
            return _cachedServiceVersion;

        // Force a health probe even when capabilities were cached from UDP without serviceVersion.
        _capabilitiesCachedAt = DateTimeOffset.MinValue;
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        return _cachedServiceVersion;
    }

    public async Task<string?> PeekServiceVersionAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = await ResolveServiceBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await httpClient.GetAsync($"{baseUrl.TrimEnd('/')}/health", cts.Token);
            if (!response.IsSuccessStatusCode)
                return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            return ParseServiceVersion(doc.RootElement);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "[LocalLanPlay] No version from {Url}", baseUrl);
            return null;
        }
    }

    public void InvalidateHealthCache() => InvalidateDiscoveryCache();

    public void ReportTransportFailure(string baseUrl, Exception? exception) => RecordConnectionFailure(baseUrl, exception);

    public void ReportServiceResponded() => RecordServiceResponded();

    public void ForgetConnectionFailures() => Interlocked.Exchange(ref _consecutiveConnectionFailures, 0);

    public Task<string?> RediscoverAsync(CancellationToken cancellationToken = default)
    {
        // Drop the learned endpoint (and its last-good fallback) so a stale address is never reused.
        InvalidateDiscoveryCache();
        return ResolveServiceBaseUrlAsync(cancellationToken);
    }

    private static bool SupportsPlayStreamQuery(IEnumerable<string> capabilities) =>
        capabilities.Any(c => string.Equals(c, "play.stream", StringComparison.OrdinalIgnoreCase));

    private static bool HasComputeHostCapability(IEnumerable<string> capabilities) =>
        capabilities.Any(c => string.Equals(c, "compute.host", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Older hosts have <c>/compute/host/*</c> but do not advertise <c>compute.host</c>.
    /// Any non-404 status means the route exists.
    /// </summary>
    private async Task<bool> ProbeComputeHostStatusAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, CombineLocalPath(baseUrl, "/compute/host/status"));
            var response = await httpClient.SendAsync(request, cts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.LogDebug("[LocalLanPlay] Compute host status probe returned 404; sharing is not advertised");
                return false;
            }

            logger.LogDebug("[LocalLanPlay] Compute host status probe returned {StatusCode}", (int)response.StatusCode);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[LocalLanPlay] Compute host status probe failed");
            return false;
        }
    }

    private static string CombineLocalPath(string baseUrl, string path) =>
        $"{baseUrl.TrimEnd('/')}{path}";

    private bool _usedRemote;

    public bool UsesRemoteCompute => remoteCompute?.IsPaired == true;

    public string? LastRemoteComputeError =>
        _usedRemote ? remoteCompute?.LastFault?.Display : null;

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = await ResolveServiceBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return false;

        if (await CheckHealthAsync(baseUrl, cancellationToken))
            return true;

        // If the service responded with an authentication or authorization failure (401/403),
        // it is running and reachable on this port. Retrying UDP discovery across the LAN is futile.
        cancellationToken.ThrowIfCancellationRequested();
        if (LastHealthStatus is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return false;

        // Don't forget the known-good endpoint after one failed probe. Ask the LAN
        // whether the service is now somewhere else. Only a reply with a different
        // endpoint replaces it; otherwise the repeated-failure rule in
        // RecordConnectionFailure decides.
        var rediscovered = await ProbeForMovedServiceAsync(baseUrl, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(rediscovered))
            return false;

        return await CheckHealthAsync(rediscovered, cancellationToken);
    }

    /// <summary>
    /// A direct UDP probe that bypasses the cache. Returns a newly discovered
    /// endpoint only when it differs from <paramref name="currentBaseUrl"/>.
    /// </summary>
    private async Task<string?> ProbeForMovedServiceAsync(string currentBaseUrl, CancellationToken cancellationToken)
    {
        var discovered = await DiscoverAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(discovered))
            return null;

        var normalized = discovered.TrimEnd('/');
        if (string.Equals(normalized, currentBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return null;

        logger.LogInformation("[LocalLanPlay] Local service moved from {Old} to {New}", currentBaseUrl, normalized);
        _mp.Service.Moved(normalized, DateTimeOffset.UtcNow);
        Interlocked.Exchange(ref _consecutiveConnectionFailures, 0);
        return normalized;
    }

    public Task<M3U8Response?> ResolveM3U8UrlAsync(string streamUrl, CancellationToken cancellationToken = default) =>
        ResolveM3U8UrlAsync(streamUrl, playerStreamName: null, resolutionStrategy: null, source: null, cancellationToken);

    public Task<M3U8Response?> ResolveM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        CancellationToken cancellationToken = default) =>
        ResolveM3U8UrlAsync(streamUrl, playerStreamName, resolutionStrategy: null, source: null, cancellationToken);

    /// <summary>
    /// Resolves one stream through the local service. It returns <c>null</c>
    /// only when the service answered and the stream has no m3u8 (HTTP error
    /// status or an empty body): a stream failure. It throws
    /// <see cref="LocalServiceUnavailableException"/> for infrastructure
    /// failures (no endpoint, our timeout, a connection failure), so callers can
    /// queue or retry instead of dropping the stream.
    /// <para>
    /// Single-flight per stream: concurrent callers for the same row share one
    /// <c>/play</c>. A caller's cancel aborts that call only when no other caller
    /// is still waiting.
    /// </para>
    /// </summary>
    public async Task<M3U8Response?> ResolveM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(streamUrl))
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildResolveKey(streamUrl, playerStreamName, resolutionStrategy, source);
        SharedResolve flight;
        var owner = false;
        lock (_resolveGate)
        {
            // A flight whose last waiter already cancelled is about to fail with a
            // cancel; a new caller starts its own instead of inheriting that cancel.
            if (_resolveFlights.TryGetValue(key, out var existing)
                && !existing.Completion.Task.IsCompleted
                && !existing.Cancellation.IsCancellationRequested)
            {
                existing.Waiters++;
                flight = existing;
                logger.LogDebug("[LocalLanPlay] Joining in-flight resolve for {Url}", streamUrl);
            }
            else
            {
                flight = new SharedResolve();
                _resolveFlights[key] = flight;
                owner = true;
            }
        }

        if (owner)
            _ = RunSharedResolveAsync(key, flight, streamUrl, playerStreamName, resolutionStrategy, source);

        try
        {
            return await flight.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_resolveGate)
            {
                if (flight.Waiters > 0)
                    flight.Waiters--;
                if (flight.Waiters == 0)
                    flight.Cancellation.Cancel();
            }

            throw;
        }
    }

    private static string BuildResolveKey(string streamUrl, string? playerStreamName, string? resolutionStrategy, string? source)
        => string.Join('\u001f', streamUrl.Trim(), playerStreamName?.Trim() ?? string.Empty,
            resolutionStrategy?.Trim() ?? string.Empty, source?.Trim() ?? string.Empty);

    private async Task RunSharedResolveAsync(
        string key,
        SharedResolve flight,
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source)
    {
        try
        {
            var result = await ResolveM3U8UrlCoreAsync(
                key, streamUrl, playerStreamName, resolutionStrategy, source, flight.Cancellation.Token).ConfigureAwait(false);
            flight.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            flight.Completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            flight.Completion.TrySetException(ex);
        }
        finally
        {
            lock (_resolveGate)
            {
                if (_resolveFlights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                    _resolveFlights.Remove(key);
            }

            // The CTS has no timer, so it is not disposed: a late waiter may still
            // call Cancel() on it, which must not throw ObjectDisposedException.
        }
    }

    private async Task<M3U8Response?> ResolveM3U8UrlCoreAsync(
        string key,
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source,
        CancellationToken cancellationToken)
    {
        _usedRemote = false;
        var baseUrl = await ResolveServiceBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            var remote = await ResolveViaRemoteAsync(streamUrl, playerStreamName, resolutionStrategy, source, cancellationToken);
            if (remote is not null || remoteCompute?.IsPaired == true)
            {
                return remote;
            }

            logger.LogWarning("[LocalLanPlay] Could not resolve local service endpoint for stream URL {Url}", streamUrl);
            throw new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.EndpointUnknown,
                "Local service endpoint not discovered");
        }

        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        // Catalog resolutionStrategy/source + transport plugins choose V2 (/v2 or legacy /mp) vs /play — never URL host sniffing.
        // Playlist CTU rewrite stays on LocalService (/v2 or legacy /mp); client has no playlist body on this path.
        // One snapshot for the whole call: the route decision and the V2 path both come from it,
        // because a refresh can reset the cached field while the background harvest runs.
        var capabilities = _cachedCapabilities;
        var useMp = ShouldUseV2Endpoint(resolutionStrategy, source, capabilities);
        var effectiveStreamName = SupportsPlayStreamQuery(capabilities)
            ? playerStreamName
            : null;
        if (!string.IsNullOrWhiteSpace(playerStreamName) && effectiveStreamName is null && !useMp)
        {
            logger.LogDebug(
                "[LocalLanPlay] Local service does not advertise play.stream; resolving without stream query param for {Url}",
                streamUrl);
        }

        // One call. A null means the service ANSWERED with no m3u8, so that's the
        // stream's verdict. It used to invalidate discovery and /play a second
        // time; every dead stream then caused a re-discovery
        // (16:51:43-16:53:03 UK time on 31 Oct 2026) and a double /play
        // (techydeals at 16:49:54 and 16:50:14).
        // /v2 has its own lane (docs/PROBE_SCHEDULING_RULES.md rules 2-5): a new
        // harvest takes a /play slot only until LocalService lists the page's chips,
        // then two FB probes run beside the background harvest. _mpPostGate keeps
        // /v2 single-flight for the whole harvest.
        if (useMp)
        {
            return await CallV2EndpointAsync(
                baseUrl, V2PageUrl.EndpointPath(capabilities), streamUrl, playerStreamName, cancellationToken);
        }

        // One slot per browser /play. A startup race holds both slots; other
        // callers wait so candidate testing cannot double the Chromium load.
        if (raceThrottle is null)
        {
            return await CallPlayEndpointAsync(baseUrl, streamUrl, effectiveStreamName, key, cancellationToken);
        }

        using (await raceThrottle.EnterAsync(cancellationToken).ConfigureAwait(false))
        {
            return await CallPlayEndpointAsync(baseUrl, streamUrl, effectiveStreamName, key, cancellationToken);
        }
    }

    /// <inheritdoc />
    public bool IsV2ChipReady(string pageUrl, string? chip)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            return _mpHarvest is { } harvest
                   && CanReuseHarvest(harvest, _mpHarvestPage, pageUrl)
                   && harvest.IsChipReady(chip);
        }
    }

    /// <inheritdoc />
    public bool RetryEarlyV2Chip(string pageUrl, string? chip)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            return _mpHarvest is { } harvest
                   && CanReuseHarvest(harvest, _mpHarvestPage, pageUrl)
                   && harvest.RetryEarlyChip(chip, EarlyChipRetryDelay);
        }
    }

    /// <inheritdoc />
    public string? V2ChipHandover(string pageUrl, string? chip)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            return _mpHarvest is { } harvest && CanReuseHarvest(harvest, _mpHarvestPage, pageUrl)
                ? harvest.HandoverOf(chip)
                : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListedV2Chips(string pageUrl)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            return _mpHarvest is { } harvest && CanReuseHarvest(harvest, _mpHarvestPage, pageUrl)
                ? harvest.Streams
                : [];
        }
    }

    /// <inheritdoc />
    public Task? PendingV2Answer(string pageUrl)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            return _mpHarvest is { IsCompleted: false, Listed.IsCompleted: false } harvest
                   && CanReuseHarvest(harvest, _mpHarvestPage, pageUrl)
                ? harvest.Listed
                : null;
        }
    }

    /// <inheritdoc />
    public V2PendingPhase CurrentV2Phase()
    {
        // No gate: it is read while publishing progress, which the harvest's own notifications reach.
        return _mpHarvest is { IsRetired: false } harvest ? harvest.Phase : V2PendingPhase.Unknown;
    }

    /// <inheritdoc />
    public IDisposable WatchV2Phase(Action changed)
    {
        _mp.PhaseChanged += changed;
        return new PhaseWatch(_mp, changed);
    }

    private sealed class PhaseWatch(V2HarvestHub hub, Action changed) : IDisposable
    {
        public void Dispose() => hub.PhaseChanged -= changed;
    }

    /// <inheritdoc />
    public bool CanStartMp(string pageUrl, string? chip)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            // A chip waiting for its early-chip retry (rule 7) would only wait in the lane.
            if (_mpHarvest is { } retrying && CanReuseHarvest(retrying, _mpHarvestPage, pageUrl) && retrying.IsRetryWaiting(chip))
                return false;
            // No harvest running: a reuse from a finished one, or a new POST, decides.
            if (_mpHarvest is not { } harvest || harvest.IsCompleted)
                return true;
            // Another page's harvest holds the single /mp: a POST would only wait on
            // _mpPostGate inside the MP lane, holding it for that whole harvest.
            if (!string.Equals(_mpHarvestPage, pageUrl, StringComparison.OrdinalIgnoreCase))
                return false;
            // Same page: a seed answers within ProbeReadyWait; a chip only once the
            // harvest can answer it (rule 7), so nothing sits in the lane waiting.
            return string.IsNullOrWhiteSpace(chip) || harvest.IsChipReady(chip);
        }
    }

    /// <inheritdoc />
    public IDisposable WantV2Page(string pageUrl, CancellationToken runToken)
    {
        AddV2Want(pageUrl);
        return new V2Want(this, pageUrl, runToken);
    }

    private void AddV2Want(string pageUrl)
    {
        lock (_mpHarvestGate)
            _mpWants[pageUrl] = _mpWants.TryGetValue(pageUrl, out var n) ? n + 1 : 1;
    }

    /// <summary>
    /// One caller or run no longer wants <paramref name="pageUrl"/>. When the last one
    /// went away because it was cancelled, the page's running harvest is cancelled so
    /// LocalService's single <c>/v2</c> (and <see cref="_mpPostGate"/>) is free for the
    /// next page. A caller that finished normally leaves the harvest running, as before.
    /// </summary>
    private void ReleaseV2Want(string pageUrl, bool cancelled)
    {
        CancellationTokenSource? cancel = null;
        lock (_mpHarvestGate)
        {
            if (_mpWants.TryGetValue(pageUrl, out var n))
            {
                if (n <= 1)
                    _mpWants.Remove(pageUrl);
                else
                    _mpWants[pageUrl] = n - 1;
            }

            if (cancelled
                && !_mpWants.ContainsKey(pageUrl)
                && _mpHarvest is { IsCompleted: false }
                && string.Equals(_mpHarvestPage, pageUrl, StringComparison.OrdinalIgnoreCase))
            {
                cancel = _mpHarvestCts;
            }
        }

        if (cancel is null)
            return;
        logger.LogInformation("[LocalLanPlay] Nobody wants the MP harvest for {StreamUrl} any more; cancelling it", pageUrl);
        try
        {
            cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class V2Want(LocalLanPlayService owner, string pageUrl, CancellationToken runToken) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.ReleaseV2Want(pageUrl, runToken.IsCancellationRequested);
        }
    }

    /// <inheritdoc />
    public Task WaitForV2HarvestChangeAsync(CancellationToken cancellationToken)
    {
        Task changed;
        Task routeChanged;
        lock (_mpHarvestGate)
        {
            // Captured before the route check, so a flip after this point wakes the waiter.
            routeChanged = RouteChangeOrNever();
            // A flip that already happened retires the harvest; the caller wakes and asks again.
            if (RetireHarvestIfRouteChangedLocked())
                return Task.CompletedTask;

            changed = _mpHarvest is { } harvest
                ? Task.WhenAny(harvest.Changed, _mpHarvestStarted.Task)
                : _mpHarvestStarted.Task;
        }

        return Task.WhenAny(changed, routeChanged).WaitAsync(cancellationToken);
    }

    /// <summary>Test seam: mark a resolve key slow, as our own <c>/play</c> timeout does.</summary>
    internal void MarkSlowForTests(string key) => _slowStreams[key] = DateTimeOffset.UtcNow;

    /// <summary>Test seam: seed discovery capabilities without hitting <c>/health</c>.</summary>
    internal void SetCapabilitiesForTests(params string[] capabilities)
    {
        _cachedCapabilities = capabilities ?? [];
        _capabilitiesCachedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// The <c>/play</c> timeout for a resolve key: the base (at least 65s), or
    /// double it (capped at 120s) for a stream that hit our timeout in the last
    /// 10 minutes.
    /// </summary>
    internal TimeSpan PlayTimeoutFor(string key)
    {
        if (_slowStreams.TryGetValue(key, out var markedAt))
        {
            if (DateTimeOffset.UtcNow - markedAt < SlowStreamMemory)
            {
                return LocalServicePlayBudget.ExtendedTimeout(_m3u8CallTimeout);
            }

            _slowStreams.TryRemove(key, out _);
        }

        return _m3u8CallTimeout;
    }

    /// <summary>Any HTTP response from the service proves the endpoint is alive.</summary>
    private void RecordServiceResponded() => Interlocked.Exchange(ref _consecutiveConnectionFailures, 0);

    /// <summary>
    /// A call got no HTTP response at all. After
    /// <see cref="ConnectionFailuresBeforeInvalidate"/> in a row, forget the
    /// endpoint so the next call rediscovers it.
    /// </summary>
    private void RecordConnectionFailure(string baseUrl, Exception? exception)
    {
        var failures = Interlocked.Increment(ref _consecutiveConnectionFailures);
        if (failures < ConnectionFailuresBeforeInvalidate)
        {
            logger.LogInformation(
                "[LocalLanPlay] Connection to local service {BaseUrl} failed ({Count}/{Max}); keeping endpoint",
                baseUrl, failures, ConnectionFailuresBeforeInvalidate);
            return;
        }

        logger.LogWarning(exception,
            "[LocalLanPlay] {Count} consecutive connection failures to {BaseUrl}; invalidating endpoint",
            failures, baseUrl);
        Interlocked.Exchange(ref _consecutiveConnectionFailures, 0);
        InvalidateDiscoveryCache();
    }

    /// <summary>
    /// No HTTP response at all: refused, reset, unreachable, DNS. An
    /// <see cref="HttpRequestException"/> that has a status code is a response.
    /// </summary>
    private static bool IsConnectionFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Sockets.SocketException or IOException)
                return true;
            if (current is HttpRequestException { StatusCode: null })
                return true;
        }

        return false;
    }

    private sealed class SharedResolve
    {
        public TaskCompletionSource<M3U8Response?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancellation { get; } = new();

        public int Waiters { get; set; } = 1;
    }

    /// <summary>
    /// Not a <c>/health</c> answer: the relay RPC carries no capability exchange with the paired
    /// host, so V2 is assumed available there. The relay asks <see cref="V2PageUrl.EndpointV2"/> and
    /// falls back to <see cref="V2PageUrl.EndpointLegacyMp"/> when the host refuses it.
    /// </summary>
    private static readonly string[] PairedHostAssumedCapabilities =
        ["play.stream", V2PageUrl.CapabilityMpChrome];

    private Task<M3U8Response?> ResolveViaRemoteAsync(
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source,
        CancellationToken cancellationToken)
    {
        if (remoteCompute?.IsPaired != true)
        {
            return Task.FromResult<M3U8Response?>(null);
        }

        _usedRemote = true;
        logger.LogInformation("[LocalLanPlay] No LAN service; resolving {Url} via paired compute host", streamUrl);
        var useMp = ShouldUseV2Endpoint(resolutionStrategy, source, PairedHostAssumedCapabilities);
        var askedUnderExit = CurrentExit;
        return StampRouteAsync(
            remoteCompute.ResolveAsync(useMp, streamUrl, playerStreamName, cancellationToken),
            CurrentWantsVpn,
            askedUnderExit);
    }

    /// <summary>
    /// Prefer matching <see cref="IPlaybackTransportPlugin"/> endpoint; require <c>v2.chrome</c> (or legacy <c>mp.chrome</c>)
    /// when the plugin selects <c>mp</c>.
    /// </summary>
    private bool ShouldUseV2Endpoint(
        string? resolutionStrategy,
        string? source,
        IEnumerable<string> capabilities)
    {
        var plugin = transportPlugins.FirstOrDefault(p => p.Matches(resolutionStrategy, source));
        if (plugin is not null)
        {
            var wantsV2 = string.Equals(plugin.LocalServiceEndpoint, "mp", StringComparison.OrdinalIgnoreCase);
            if (!wantsV2)
                return false;

            return V2PageUrl.SupportsV2Chrome(capabilities);
        }

        return V2PageUrl.IsV2(resolutionStrategy, source)
            && V2PageUrl.SupportsV2Chrome(capabilities);
    }

    private async Task RefreshCapabilitiesIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_capabilitiesCachedAt != DateTimeOffset.MinValue
            && DateTimeOffset.UtcNow - _capabilitiesCachedAt < DiscoveryCacheTtl
            && _cachedCapabilities.Length > 0)
        {
            return;
        }

        var baseUrl = await ResolveServiceBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _cachedCapabilities = [];
            _capabilitiesCachedAt = DateTimeOffset.UtcNow;
            return;
        }

        _cachedCapabilities = await FetchCapabilitiesFromHealthAsync(baseUrl, cancellationToken);
        _capabilitiesCachedAt = DateTimeOffset.UtcNow;
    }

    private async Task<string[]> FetchCapabilitiesFromHealthAsync(string baseUrl, CancellationToken cancellationToken)
    {
        var healthUrl = $"{baseUrl.TrimEnd('/')}/health";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var response = await httpClient.GetAsync(healthUrl, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                ForgetBrowserReady(baseUrl);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning("[LocalLanPlay] Health check rejected with 401 Unauthorized reading capabilities from {Url}", healthUrl);
                }
                else if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    logger.LogWarning("[LocalLanPlay] Health check rejected with 403 Forbidden reading capabilities from {Url}", healthUrl);
                }
                return [];
            }

            var json = response.Content != null
                ? await response.Content.ReadAsStringAsync(cts.Token)
                : string.Empty;
            if (string.IsNullOrWhiteSpace(json))
            {
                ForgetBrowserReady(baseUrl);
                return [];
            }

            using var doc = JsonDocument.Parse(json);
            ApplyHealthPayload(baseUrl, doc.RootElement);
            return _cachedCapabilities;
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            throw ToCallerCancellation(ex, cancellationToken);
        }
        catch (Exception ex)
        {
            ForgetBrowserReady(baseUrl);
            logger.LogDebug(ex, "[LocalLanPlay] Failed to read capabilities from {Url}", healthUrl);
            return [];
        }
    }

    private void ApplyHealthPayload(string baseUrl, JsonElement root)
    {
        _cachedCapabilities = ParseCapabilities(root);
        _cachedServiceVersion = ParseServiceVersion(root) ?? _cachedServiceVersion;
        // Additive field: an older service omits it, which reads as "no opinion" (null), never as not ready.
        if (root.TryGetProperty("browserReady", out var ready)
            && ready.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            _browserReady[EndpointKey(baseUrl)] = ready.ValueKind == JsonValueKind.True;
        }
        else
        {
            ForgetBrowserReady(baseUrl);
        }
    }

    /// <summary>
    /// <c>browserReady</c> from the last <c>/health</c> of <paramref name="baseUrl"/>: false while that service is
    /// still installing its browser; null when it does not say (older builds), has not been asked, or its last
    /// health call failed. Kept per endpoint so one service never gates another, and never held past a failure.
    /// </summary>
    internal bool? BrowserReadyFor(string baseUrl) =>
        _browserReady.TryGetValue(EndpointKey(baseUrl), out var ready) ? ready : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _browserReady =
        new(StringComparer.OrdinalIgnoreCase);

    private static string EndpointKey(string baseUrl) => baseUrl.TrimEnd('/');

    private void ForgetBrowserReady(string baseUrl) => _browserReady.TryRemove(EndpointKey(baseUrl), out _);

    private static string[] ParseCapabilities(JsonElement root)
    {
        if (!root.TryGetProperty("capabilities", out var capabilitiesElement)
            || capabilitiesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return capabilitiesElement.EnumerateArray()
            .Select(element => element.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    /// <summary>
    /// Reads package semver from <c>/health</c> (<c>version</c>) or UDP (<c>serviceVersion</c>).
    /// Discovery protocol <c>version</c> is an int and is ignored here.
    /// </summary>
    private static string? ParseServiceVersion(JsonElement root)
    {
        if (root.TryGetProperty("serviceVersion", out var serviceVersionEl)
            && serviceVersionEl.ValueKind == JsonValueKind.String)
        {
            var serviceVersion = serviceVersionEl.GetString();
            if (!string.IsNullOrWhiteSpace(serviceVersion))
                return serviceVersion.Trim();
        }

        if (root.TryGetProperty("version", out var versionEl)
            && versionEl.ValueKind == JsonValueKind.String)
        {
            var version = versionEl.GetString();
            if (!string.IsNullOrWhiteSpace(version))
                return version.Trim();
        }

        return null;
    }

    private async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken)
    {
        var healthUrl = $"{baseUrl.TrimEnd('/')}/health";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var response = await httpClient.GetAsync(healthUrl, cts.Token);
            LastHealthStatus = response.StatusCode;
            RecordServiceResponded();
            var isOk = response.IsSuccessStatusCode;
            if (!isOk)
            {
                ForgetBrowserReady(baseUrl);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning(
                        "[LocalLanPlay] Health check rejected with 401 Unauthorized for {Url}. Access token missing, expired, or invalid.",
                        healthUrl);
                }
                else if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    logger.LogWarning(
                        "[LocalLanPlay] Health check rejected with 403 Forbidden for {Url}. User lacks stream-viewer role.",
                        healthUrl);
                }
                else
                {
                    logger.LogInformation(
                        "[LocalLanPlay] Health check failed for {Url} with status {StatusCode}. Local service may be unavailable or misconfigured.",
                        healthUrl, response.StatusCode);
                }
            }
            else
            {
                logger.LogDebug("[LocalLanPlay] Health check successful for {Url}", healthUrl);
                var json = response.Content != null
                    ? await response.Content.ReadAsStringAsync(cts.Token)
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    ApplyHealthPayload(baseUrl, doc.RootElement);
                    _capabilitiesCachedAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    ForgetBrowserReady(baseUrl);
                }
            }

            return isOk;
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            throw ToCallerCancellation(ex, cancellationToken);
        }
        catch (Exception ex)
        {
            ForgetBrowserReady(baseUrl);
            LastHealthStatus = null;
            logger.LogInformation(ex, "[LocalLanPlay] Health check request failed for {Url}. " +
                "Unable to connect to discovered local service endpoint.",
                healthUrl);
            // Only "nothing answered" counts: a refused connection, or our 3s
            // timeout with nothing back. A bad health body is still a response.
            if (LocalServiceNoAnswer.IsNoAnswer(ex))
                RecordConnectionFailure(baseUrl, ex);
            return false;
        }
    }

    /// <summary>Our own cap on one /v2 harvest (settable for tests).</summary>
    internal TimeSpan V2HarvestTimeout { get; set; } = TimeSpan.FromSeconds(330);

    private async Task<M3U8Response?> CallV2EndpointAsync(
        string baseUrl,
        string path,
        string streamUrl,
        string? playerStreamName,
        CancellationToken cancellationToken)
    {
        if (IsV2DisabledRemembered(baseUrl))
        {
            throw V2DisabledException();
        }

        // This caller wants the page while it waits. Its cancel cancels the harvest
        // only if nobody else (another caller, a resolver run) still wants it.
        AddV2Want(streamUrl);
        try
        {
            return await CallV2EndpointCoreAsync(baseUrl, path, streamUrl, playerStreamName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseV2Want(streamUrl, cancellationToken.IsCancellationRequested);
        }
    }

    private async Task<M3U8Response?> CallV2EndpointCoreAsync(
        string baseUrl,
        string path,
        string streamUrl,
        string? playerStreamName,
        CancellationToken cancellationToken)
    {
        if (TryReuseV2Harvest(streamUrl) is { } running)
        {
            return await HandOverAsync(baseUrl, path, running, streamUrl, playerStreamName, cancellationToken).ConfigureAwait(false);
        }

        // One POST /mp at LocalService at a time; the gate is released when that
        // harvest ends (ReadV2HarvestAsync finally), not when its seed returns.
        await _mpPostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var reused = TryReuseV2Harvest(streamUrl);
        IDisposable? slot = null;
        if (reused is null && !IsV2DisabledRemembered(baseUrl) && raceThrottle is not null)
        {
            // Rule 2: a new harvest counts as a LocalService session until the page's
            // chips are listed (ReleaseSlotWhenListedAsync), so LocalService never runs
            // more than 2 sessions while the page loads.
            // Never wait for a slot while holding the POST gate: a playback switch may need the
            // gate while testing is held back, and neither would move.
            using var turn = raceThrottle.QueueTurn();
            var gateHeld = true;
            try
            {
                while ((slot = turn.TryEnter()) is null)
                {
                    _mpPostGate.Release();
                    gateHeld = false;
                    await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!_mpPostGate.Wait(0))
                    {
                        turn.Dispose();
                        await _mpPostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    gateHeld = true;
                    reused = TryReuseV2Harvest(streamUrl);
                    if (reused is not null || IsV2DisabledRemembered(baseUrl))
                        break;
                }

                if (slot is not null)
                    Timing.Log(logger, "slot-grant", ("lane", "mp-seed"), ("page", ProbeTimingLog.Host(streamUrl)));
            }
            catch
            {
                if (gateHeld)
                    _mpPostGate.Release();
                throw;
            }
        }

        V2HarvestSession? harvest = null;
        CancellationTokenSource? harvestCts = null;
        TaskCompletionSource? started = null;
        lock (_mpHarvestGate)
        {
            if (reused is null && !IsV2DisabledRemembered(baseUrl))
            {
                // Rule 7: while a stream plays with no backup (BackupWanted), playlist-only
                // chips are handed over at once instead of after ProbeReadyWait.
                var throttle = raceThrottle;
                harvest = new V2HarvestSession(Time, handOverPlaylistOnlyNow: () => throttle?.BackupWanted == true)
                {
                    EndpointPath = path,
                    WantsVpn = CurrentWantsVpn,
                    ExitGeneration = CurrentExit,
                    ServiceIdentity = CurrentServiceIdentity,
                };
                harvestCts = new CancellationTokenSource();
                // The handle is not kept: the watch lasts as long as the harvest.
                _ = harvest.WatchPhase(_mp.NotifyPhaseChanged);
                _mpHarvest = harvest;
                _mpHarvestPage = streamUrl;
                _mpHarvestCts = harvestCts;
                started = _mpHarvestStarted;
                _mpHarvestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        if (harvest is null)
        {
            // Another caller started this page's harvest while we waited, or MP was
            // switched off meanwhile: no POST from us.
            slot?.Dispose();
            _mpPostGate.Release();
            if (reused is null)
                throw V2DisabledException();
            return await HandOverAsync(baseUrl, path, reused, streamUrl, playerStreamName, cancellationToken).ConfigureAwait(false);
        }

        started!.TrySetResult();
        _ = ReadV2HarvestAsync(baseUrl, path, streamUrl, playerStreamName, harvest, harvestCts!, slot);
        return await HandOverAsync(baseUrl, path, harvest, streamUrl, playerStreamName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A labeled wait on the harvest, logged as a <c>[probe-timing]</c> chip handover.
    /// A page LocalService confirmed empty (<c>no-player</c>, no chips, no playlist) answers
    /// with an empty response flagged <see cref="M3U8Response.ConfirmedEmpty"/> instead of a
    /// bare <c>null</c>, so the resolver can tell it from a transient miss.
    /// </summary>
    private async Task<M3U8Response?> HandOverAsync(
        string baseUrl,
        string path,
        V2HarvestSession harvest,
        string streamUrl,
        string? label,
        CancellationToken cancellationToken)
    {
        // A route flip wakes this waiter too: a harvest started under the other route is never handed
        // over (its chips and playlists are bound to that route), so the call POSTs afresh instead.
        M3U8Response? response;
        try
        {
            if (IsStaleRoute(harvest))
                return await ReissueAfterRouteChangeAsync(baseUrl, path, harvest, streamUrl, label, cancellationToken).ConfigureAwait(false);

            var routeChanged = RouteChangeOrNever();
            var waiting = harvest.WaitForAsync(label, cancellationToken);
            await Task.WhenAny(waiting, routeChanged).ConfigureAwait(false);
            if (IsStaleRoute(harvest))
                return await ReissueAfterRouteChangeAsync(baseUrl, path, harvest, streamUrl, label, cancellationToken).ConfigureAwait(false);

            response = await waiting.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsStaleRoute(harvest))
        {
            // The harvest was cancelled by the route retirement, not by the caller.
            return await ReissueAfterRouteChangeAsync(baseUrl, path, harvest, streamUrl, label, cancellationToken).ConfigureAwait(false);
        }

        if (response is null && harvest.IsConfirmedEmpty)
        {
            logger.LogInformation(
                "[LocalLanPlay] {Page} is confirmed empty (reason {Reason}); no player and no chips",
                ProbeTimingLog.Host(streamUrl), harvest.Reason);
            return M3U8Response.ForConfirmedEmptyPage();
        }

        if (!string.IsNullOrWhiteSpace(label) && response is not null)
        {
            Timing.Log(logger, "chip-handover",
                ("chip", label.Trim()),
                ("page", ProbeTimingLog.Host(streamUrl)),
                ("handover", harvest.HandoverOf(label) ?? "unknown"),
                ("playlist", !string.IsNullOrWhiteSpace(response.Url)),
                ("cdn", ProbeTimingLog.Host(response.Url)));
        }

        // The playlist and its segment tokens belong to the route the harvest started under.
        if (response is not null)
        {
            response.ResolvedUnderVpn = harvest.WantsVpn;
            response.ResolvedUnderExit = harvest.ExitGeneration;
        }

        return response;
    }

    /// <summary>
    /// Rule 2: give the harvest's throttle slot back once LocalService has listed the
    /// page's chips (or sent a chip, or the harvest ended), or when the seed gives up
    /// after <see cref="V2HarvestSession.ProbeReadyWait"/>. The harvest carries on in
    /// the background on <see cref="_mpPostGate"/> alone.
    /// </summary>
    private async Task ReleaseSlotWhenListedAsync(V2HarvestSession harvest, IDisposable slot, string streamUrl)
    {
        var reason = "listed";
        try
        {
            await harvest.Listed.WaitAsync(harvest.ProbeReadyWait, Time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            reason = "timeout";
        }
        finally
        {
            slot.Dispose();
            Timing.Log(logger, "slot-release", ("lane", "mp-seed"), ("page", ProbeTimingLog.Host(streamUrl)), ("reason", reason));
        }
    }

    /// <summary><c>[probe-timing]</c>: when the page listed its chips and when each chip line arrived.</summary>
    private void LogHarvestLine(string streamUrl, V2PlayEvent ev)
    {
        if (ev.IsTimeLimit)
        {
            logger.LogInformation(
                "[LocalLanPlay] {Page} hit LocalService's time limit: {Error}. Slow, not dead",
                ProbeTimingLog.Host(streamUrl), ev.Error);
        }
        else if (ev.Type == "chips" && ev.Streams is { Count: > 0 } chips)
        {
            Timing.Log(logger, "mp-chips", ("page", ProbeTimingLog.Host(streamUrl)), ("count", chips.Count), ("chips", string.Join(",", chips)));
        }
        else if (ev.Type == "chip")
        {
            Timing.Log(logger, "chip-listed",
                ("chip", (ev.SelectedStream ?? ev.Label)?.Trim()),
                ("page", ProbeTimingLog.Host(streamUrl)),
                ("playlist", !string.IsNullOrWhiteSpace(ev.Url)),
                ("probe_ready", V2RewrittenSegment.HasProbeReady(ev.RewrittenSegments)));
        }
    }

    /// <summary>
    /// Whether the connection currently routes LocalService through the VPN (the VPN header is
    /// only sent when it does not, so no connection means the default: on).
    /// </summary>
    private bool CurrentWantsVpn => connection?.WantsVpn != false;

    private int CurrentExit => connection?.ExitGeneration ?? 0;

    private static async Task<M3U8Response?> StampRouteAsync(
        Task<M3U8Response?> resolving, bool askedUnderVpn, int askedUnderExit)
    {
        var response = await resolving.ConfigureAwait(false);
        if (response is not null)
        {
            response.ResolvedUnderVpn = askedUnderVpn;
            response.ResolvedUnderExit = askedUnderExit;
        }

        return response;
    }

    /// <summary>
    /// Records the instance id of the announcement the endpoint policy accepted (LocalService advertises
    /// its machine name). Called only after a non-null choice (see <see cref="ChooseFromAnnouncementAsync"/>),
    /// into the state every instance shares. A different instance accepted is a different LocalService:
    /// harvests minted by the old one retire.
    /// </summary>
    internal void NoteServiceInstance(string? instanceId) => _mp.Service.NoteAccepted(instanceId);

    /// <summary>
    /// Which LocalService a harvest was minted by: the endpoint, the instance it advertised and an epoch
    /// that moves each time the Client loses the endpoint (repeated connection failures, a moved service,
    /// a trust reset). It is read from the app-wide <see cref="SharedLocalServiceState"/> (never from
    /// per-instance fields), so the resolver, <c>ApiService</c> and the prewarmer all see one identity.
    /// LocalService names itself by machine name, not by process, so a restart on the same endpoint is
    /// only visible as that loss; <see cref="V2HarvestSession.VerdictMemory"/> (counted from the end of
    /// the harvest) is the backstop for the rest. No protocol marker exists for it, none is invented.
    /// </summary>
    private string CurrentServiceIdentity => _mp.Service.Identity;

    internal string CurrentServiceIdentityForTests => CurrentServiceIdentity;

    private bool CanReuseHarvest(V2HarvestSession harvest, string? page, string streamUrl) =>
        harvest.ExitGeneration == CurrentExit
        && harvest.CanReuseFor(page, streamUrl, CurrentWantsVpn, CurrentServiceIdentity);

    /// <summary>Never completes: the route signal when there is no connection (the route cannot change).</summary>
    private static readonly Task NeverRouteChanges = new TaskCompletionSource().Task;

    private Task RouteChangeOrNever() => connection?.RouteChanged ?? NeverRouteChanges;

    /// <summary>
    /// A harvest answers only for the route it started under: its segment tokens are bound to the
    /// exit (the tunnel IP when the VPN was on), so a direct fetch of its chips gets 471. A retired
    /// harvest, or one whose route no longer matches, must not answer anyone.
    /// </summary>
    private bool IsStaleRoute(V2HarvestSession harvest) =>
        harvest.IsRetired || HarvestIdentityChanged(harvest);

    private bool HarvestIdentityChanged(V2HarvestSession harvest) =>
        harvest.WantsVpn != CurrentWantsVpn
        || harvest.ExitGeneration != CurrentExit
        || !string.Equals(harvest.ServiceIdentity, CurrentServiceIdentity, StringComparison.Ordinal);

    /// <summary>
    /// When the VPN route has changed since the harvest started, retire it (no stale chips,
    /// playlists or replays are served) and let the next call POST afresh. Nothing is marked dead.
    /// Caller holds the harvest gate. Returns true when a harvest was retired.
    /// </summary>
    private bool RetireHarvestIfRouteChangedLocked()
    {
        if (_mpHarvest is not { } harvest || !HarvestIdentityChanged(harvest))
            return false;

        var cts = _mpHarvestCts;
        logger.LogInformation(
            "[LocalLanPlay] V2 harvest identity changed (route was {Was}, now {Now}; exit {Exit}; local service {ServiceChanged}); dropping the harvest minted under the old one",
            harvest.WantsVpn ? "vpn" : "direct", CurrentWantsVpn ? "vpn" : "direct",
            harvest.ExitGeneration == CurrentExit ? "unchanged" : "changed",
            string.Equals(harvest.ServiceIdentity, CurrentServiceIdentity, StringComparison.Ordinal) ? "unchanged" : "changed");
        _mpHarvest = null;
        _mpHarvestPage = null;
        _mpHarvestCts = null;
        harvest.Retire();
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>
    /// A waiter whose harvest went stale under a route flip asks again: the caller retires the
    /// harvest (if it is still the current one) and runs the call afresh under the current route.
    /// </summary>
    private async Task<M3U8Response?> ReissueAfterRouteChangeAsync(
        string baseUrl,
        string path,
        V2HarvestSession harvest,
        string streamUrl,
        string? label,
        CancellationToken cancellationToken)
    {
        lock (_mpHarvestGate)
            RetireHarvestIfRouteChangedLocked();
        harvest.Retire();
        logger.LogInformation(
            "[LocalLanPlay] VPN route changed while waiting on {StreamUrl}; asking again under the current route",
            ProbeTimingLog.Host(streamUrl));
        return await CallV2EndpointCoreAsync(baseUrl, path, streamUrl, label, cancellationToken).ConfigureAwait(false);
    }

    private V2HarvestSession? TryReuseV2Harvest(string streamUrl)
    {
        lock (_mpHarvestGate)
        {
            RetireHarvestIfRouteChangedLocked();
            if (_mpHarvest is not { } current)
                return null;

            var reusable = CanReuseHarvest(current, _mpHarvestPage, streamUrl);
            LogReuseDecision(current, _mpHarvestPage, streamUrl, reusable);
            return reusable ? current : null;
        }
    }

    /// <summary>
    /// Says which branch served (or refused) a FINISHED harvest, so a live run can prove whether a
    /// replay was the route, the service or the age: no URLs, hosts or tokens, only the facts.
    /// A harvest still running is joined silently (it is not a replay).
    /// </summary>
    private void LogReuseDecision(V2HarvestSession harvest, string? page, string streamUrl, bool reusable)
    {
        if (harvest.CompletedAge is not { } age)
            return;

        logger.LogInformation(
            "[LocalLanPlay] V2 harvest {Decision}: age {AgeSeconds:F0}s of {LimitSeconds:F0}s, harvest route {HarvestRoute} now {Route}, local service identity {Identity}, same page {SamePage}",
            reusable ? "reused" : "not reused",
            age.TotalSeconds,
            V2HarvestSession.VerdictMemory.TotalSeconds,
            harvest.WantsVpn ? "vpn" : "direct",
            CurrentWantsVpn ? "vpn" : "direct",
            string.Equals(harvest.ServiceIdentity, CurrentServiceIdentity, StringComparison.Ordinal) ? "matched" : "changed",
            string.Equals(page, streamUrl, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="path">
    /// The V2 route chosen with the capability snapshot that selected V2 at the call site
    /// (<see cref="V2PageUrl.EndpointPath"/>); never re-read from the mutable capability
    /// cache, which a refresh can reset while this background task runs.
    /// </param>
    private async Task ReadV2HarvestAsync(
        string baseUrl,
        string path,
        string streamUrl,
        string? playerStreamName,
        V2HarvestSession harvest,
        CancellationTokenSource harvestCts,
        IDisposable? slot)
    {
        var url = $"{baseUrl.TrimEnd('/')}{path}";
        // The harvest's own lifetime: cancelled only when nobody wants the page any
        // more (ReleaseV2Want), never by one caller among several.
        var cancellationToken = harvestCts.Token;
        if (slot is not null)
            _ = ReleaseSlotWhenListedAsync(harvest, slot, streamUrl);
        try
        {
            using var harvestTimeout = new CancellationTokenSource(V2HarvestTimeout, Time);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, harvestTimeout.Token);

            var payload = JsonSerializer.Serialize(new
            {
                pageUrl = streamUrl,
                stream = string.IsNullOrWhiteSpace(playerStreamName) ? null : playerStreamName.Trim(),
                streamResults = true
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            ApplyDohHeaders(request);
            ApplyScrapeHealthHeaders(request);
            request.Headers.TryAddWithoutValidation(V2Ndjson.RequestHeaderName, "1");
            request.Headers.TryAddWithoutValidation(V2Ndjson.ProgressHeaderName, "1");
            request.Headers.Accept.ParseAdd(V2Ndjson.ContentType);
            logger.LogInformation(
                "[LocalLanPlay] Resolving MP stream via POST {Url}{StreamSuffix} (stream)",
                url,
                string.IsNullOrWhiteSpace(playerStreamName) ? "" : $" (stream={playerStreamName.Trim()})");
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            RecordServiceResponded();
            // A 401/403 or a 5xx is the service talking about itself, not about
            // the stream: fail the harvest as infrastructure so the resolver
            // defers the row (never Failed, never reported). Only a 2xx with no
            // playlist, or a 4xx such as 404 "M3U8 not captured", is a verdict.
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                logger.LogWarning(
                    "[LocalLanPlay] POST {Path} rejected with 401 Unauthorized for {StreamUrl}. Local service requires a valid Auth0 access token.",
                    path, streamUrl);
                harvest.Fail(new LocalServiceUnavailableException(
                    LocalServiceUnavailableReason.Unauthorized, $"POST {path} rejected with 401 Unauthorized"));
                return;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                logger.LogWarning(
                    "[LocalLanPlay] POST {Path} rejected with 403 Forbidden for {StreamUrl}. User lacks required stream-viewer role.",
                    path, streamUrl);
                harvest.Fail(new LocalServiceUnavailableException(
                    LocalServiceUnavailableReason.Unauthorized, $"POST {path} rejected with 403 Forbidden"));
                return;
            }

            if ((int)response.StatusCode >= 500)
            {
                var body = await ReadErrorBodyAsync(response, cts.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.GatewayTimeout
                    && V2Ndjson.ParseLine(body) is { IsTimeLimit: true } timeLimit)
                {
                    logger.LogInformation(
                        "[LocalLanPlay] POST {Path} hit LocalService's time limit for {StreamUrl}: {Error}. Slow, not dead",
                        path, streamUrl, timeLimit.Error);
                    harvest.Apply(timeLimit);
                }
                else if (IsV2ScrapeDisabled(body))
                {
                    RememberV2Disabled(baseUrl);
                    logger.LogInformation(
                        "[LocalLanPlay] POST {Path} rejected by {BaseUrl}: V2/MP scrape disabled. {StreamUrl} is unavailable here, not dead (deferred, not reported)",
                        path, baseUrl, streamUrl);
                    harvest.Fail(V2DisabledException());
                }
                else if (LocalServicePlayFailure.TryParseVpnRefusal((int)response.StatusCode, body, out var vpnRefusalInfo, out var vpnRefusal))
                {
                    logger.LogWarning(
                        "[LocalLanPlay] POST {Path} refused for {StreamUrl}: LocalService says \"{Refusal}\" (this Client wants VPN). Deferred, not dead",
                        path, streamUrl, vpnRefusal);
                    harvest.Fail(LocalServicePlayFailure.VpnRefusedFailure(vpnRefusalInfo));
                }
                else if (LocalServicePlayFailure.TryDescribeNotReady(
                             (int)response.StatusCode, body, RetryAfterOf(response), out var notReadyWait))
                {
                    logger.LogInformation(
                        "[LocalLanPlay] POST {Path} returned 503 not ready for {StreamUrl}; retry after {Seconds}s. Deferred, not dead",
                        path, streamUrl, notReadyWait.TotalSeconds);
                    harvest.Fail(NotReadyException(notReadyWait));
                }
                else
                {
                    logger.LogWarning(
                        "[LocalLanPlay] POST {Path} returned {StatusCode} for {StreamUrl}: {Body}. Local service error, not a stream verdict",
                        path, (int)response.StatusCode, streamUrl, body);
                    harvest.Fail(new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.ServiceError,
                        $"POST {path} returned {(int)response.StatusCode}"));
                }

                return;
            }

            if (response.Content is null)
            {
                harvest.Complete(failed: true);
                return;
            }

            if (!V2Ndjson.IsNdjson(response.Content.Headers.ContentType?.MediaType))
            {
                var json = await response.Content.ReadAsStringAsync(cts.Token);
                M3U8Response? result = null;
                if (!string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        result = JsonSerializer.Deserialize<M3U8Response>(json,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    catch (JsonException ex)
                    {
                        logger.LogDebug(ex, "[LocalLanPlay] Failed to deserialize POST {Path} response body as JSON", path);
                    }
                }

                if (result is not null)
                {
                    harvest.ApplyLegacy(result);
                }
                else
                {
                    harvest.Complete(failed: true);
                }

                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            await foreach (var line in V2Ndjson.ReadLinesAsync(stream, cts.Token))
            {
                var ev = V2Ndjson.ParseLine(line);
                if (ev is not null)
                {
                    harvest.Apply(ev);
                    LogHarvestLine(streamUrl, ev);
                }
            }

            if (!harvest.IsCompleted)
            {
                harvest.Complete(failed: false);
            }

            logger.LogInformation(
                "[LocalLanPlay] Finished MP harvest for {StreamUrl} chips={Chips}",
                streamUrl,
                harvest.Streams.Count == 0 ? "(none)" : string.Join(", ", harvest.Streams));
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            // Android aborts a cancelled socket as SocketException 125 wrapped
            // in HttpRequestException, not OperationCanceledException. Completing
            // the harvest as a failure makes the caller invalidate discovery.
            logger.LogDebug(ex, "[LocalLanPlay] POST {Path} cancelled for {StreamUrl}", path, streamUrl);
            harvest.Cancel();
        }
        catch (Exception ex) when (ex is OperationCanceledException)
        {
            // Our V2HarvestTimeout, not the caller. Chrome may still be soaking:
            // that proves nothing about the stream.
            var alive = false;
            try
            {
                alive = await CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception healthEx) when (IsCallerCancellation(healthEx, cancellationToken))
            {
                harvest.Cancel();
                return;
            }
            catch (Exception healthEx)
            {
                logger.LogDebug(healthEx, "[LocalLanPlay] Health check after POST {Path} timeout failed", path);
            }

            logger.LogInformation(
                "[LocalLanPlay] POST {Path} for {StreamUrl} exceeded our {Timeout}s timeout (service alive: {Alive}); deferring, not failing",
                path, streamUrl, V2HarvestTimeout.TotalSeconds, alive);
            harvest.Fail(new LocalServiceUnavailableException(
                alive || LastHealthStatus is not null
                    ? LocalServiceUnavailableReason.CallTimeout
                    : LocalServiceUnavailableReason.ConnectionFailed,
                $"POST {path} exceeded {V2HarvestTimeout.TotalSeconds:F0}s", ex));
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            logger.LogInformation(ex, "[LocalLanPlay] Could not connect to local service {BaseUrl} for POST {Path} {StreamUrl}",
                baseUrl, path, streamUrl);
            if (LocalServiceNoAnswer.IsNoAnswer(ex))
                RecordConnectionFailure(baseUrl, ex);
            harvest.Fail(new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.ConnectionFailed,
                $"Connection to local service failed during POST {path}", ex));
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "[LocalLanPlay] Failed POST {Path} via {BaseUrl} for {StreamUrl}",
                path, baseUrl, streamUrl);
            harvest.Fail(new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.ConnectionFailed,
                $"POST {path} failed", ex));
        }
        finally
        {
            // Every path above ends the harvest; make sure, then free the slot (if the
            // chip list never came) and the /v2 lane.
            if (!harvest.IsCompleted)
                harvest.Complete(failed: true);
            slot?.Dispose();
            lock (_mpHarvestGate)
            {
                if (ReferenceEquals(_mpHarvestCts, harvestCts))
                    _mpHarvestCts = null;
            }

            _mpPostGate.Release();
        }
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
            return string.Empty;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return body.Length > 500 ? body[..500] : body;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// LocalService answers <c>503 {"error":"V2/MP scrape disabled on this local service"}</c>
    /// when its MP gate is off (log line: <c>/v2 rejected: V2/MP scrape disabled</c>).
    /// </summary>
    internal static bool IsV2ScrapeDisabled(string? body) =>
        !string.IsNullOrEmpty(body)
        && body.Contains("scrape disabled", StringComparison.OrdinalIgnoreCase);

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response) =>
        response.Headers.RetryAfter is { } header
            ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
            : null;

    private static LocalServiceUnavailableException NotReadyException(TimeSpan wait) =>
        new(LocalServiceUnavailableReason.NotReady, "Local service is starting (its browser is still installing)")
        {
            RetryAfter = wait,
        };

    private static LocalServiceUnavailableException V2DisabledException() =>
        new(LocalServiceUnavailableReason.V2Disabled, "V2/MP scrape disabled on the local service");

    private void RememberV2Disabled(string baseUrl)
    {
        lock (_mpDisabledGate)
        {
            _mpDisabledBaseUrl = baseUrl;
            _mpDisabledAt = Clock();
        }
    }

    private bool IsV2DisabledRemembered(string baseUrl)
    {
        lock (_mpDisabledGate)
        {
            if (_mpDisabledBaseUrl is null)
                return false;
            if (!string.Equals(_mpDisabledBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase)
                || Clock() - _mpDisabledAt >= V2DisabledMemory)
            {
                _mpDisabledBaseUrl = null;
                return false;
            }

            return true;
        }
    }

    private async Task<M3U8Response?> CallPlayEndpointAsync(
        string baseUrl,
        string streamUrl,
        string? playerStreamName,
        string resolveKey,
        CancellationToken cancellationToken)
    {
        var url = $"{baseUrl.TrimEnd('/')}/play/{Uri.EscapeDataString(streamUrl)}";
        var callTimeout = PlayTimeoutFor(resolveKey);
        if (!string.IsNullOrWhiteSpace(playerStreamName))
        {
            url += $"?stream={Uri.EscapeDataString(playerStreamName.Trim())}";
        }

        // /health said the browser is still installing: do not send a scrape that can only be refused.
        // Look again first (it may be ready now); older services never say, so this never fires for them.
        if (BrowserReadyFor(baseUrl) == false)
        {
            await CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            if (BrowserReadyFor(baseUrl) == false)
            {
                logger.LogInformation("[LocalLanPlay] /health says the browser is not ready; not asking /play for {StreamUrl} yet", streamUrl);
                throw NotReadyException(LocalServicePlayFailure.DefaultNotReadyWait);
            }
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(callTimeout);

            logger.LogDebug("[LocalLanPlay] Resolving stream via local service: {Url} (timeout {Timeout}s)",
                url, callTimeout.TotalSeconds);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyDohHeaders(request);
            ApplyScrapeHealthHeaders(request);
            // The route this call goes out under (the VPN header is set from it above).
            var routeWantsVpn = CurrentWantsVpn;
            var routeExit = CurrentExit;
            var response = await httpClient.SendAsync(request, cts.Token);
            RecordServiceResponded();
            _slowStreams.TryRemove(resolveKey, out _);
            var json = response.Content != null
                ? await response.Content.ReadAsStringAsync(cts.Token)
                : string.Empty;

            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning(
                        "[LocalLanPlay] GET /play rejected with 401 Unauthorized for {StreamUrl}. Local service requires a valid Auth0 access token.",
                        streamUrl);
                    // Our token, not the stream: never a Failed row or a crowd report.
                    throw new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.Unauthorized, "GET /play rejected with 401 Unauthorized");
                }
                else if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    logger.LogWarning(
                        "[LocalLanPlay] GET /play rejected with 403 Forbidden for {StreamUrl}. User lacks required stream-viewer role.",
                        streamUrl);
                    throw new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.Unauthorized, "GET /play rejected with 403 Forbidden");
                }
                else if (LocalServicePlayFailure.TryParseVpnRefusal((int)response.StatusCode, json, out var vpnRefusalInfo, out var vpnRefusal))
                {
                    // This Client wants VPN and LocalService has no live exit for it. Not a verdict on
                    // the stream and not a service fault: defer, never fail, never count as tested.
                    logger.LogWarning(
                        "[LocalLanPlay] GET /play refused for {StreamUrl}: LocalService says \"{Refusal}\" (this Client wants VPN). Deferred, not dead",
                        streamUrl, vpnRefusal);
                    throw LocalServicePlayFailure.VpnRefusedFailure(vpnRefusalInfo);
                }
                else if (LocalServicePlayFailure.TryDescribeNotReady(
                             (int)response.StatusCode, json, RetryAfterOf(response), out var notReadyWait))
                {
                    // The service is starting (its browser is still installing). Not a verdict on the stream:
                    // defer it, and ask again after the delay the service named.
                    logger.LogInformation(
                        "[LocalLanPlay] GET /play returned 503 not ready for {StreamUrl}; retry after {Seconds}s. Deferred, not dead",
                        streamUrl, notReadyWait.TotalSeconds);
                    throw NotReadyException(notReadyWait);
                }
                else if (LocalServicePlayFailure.TryDescribeCdnUnreachable((int)response.StatusCode, json, out var cdnReason))
                {
                    // The service ran, but could not reach the stream's CDN (IP block,
                    // CDN down). Not a dead stream: defer it for the CDN recheck.
                    logger.LogWarning(
                        "[LocalLanPlay] GET /play returned {StatusCode} for {StreamUrl}: CDN unreachable ({Reason}). Deferred, not dead",
                        (int)response.StatusCode, streamUrl, cdnReason);
                    throw new LocalServiceUnavailableException(
                        LocalServiceUnavailableReason.CdnUnreachable,
                        $"{CdnReachabilityPolicy.RecheckingMessage} ({cdnReason})");
                }
                else
                {
                    logger.LogWarning(
                        "[LocalLanPlay] GET /play returned {StatusCode} for {StreamUrl}: {Failure}",
                        response.StatusCode, streamUrl, LocalServicePlayFailure.Describe(json));
                }

                return null;
            }

            M3U8Response? result = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    result = JsonSerializer.Deserialize<M3U8Response>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "[LocalLanPlay] Failed to deserialize GET /play response body: {Body}", json);
                }
            }

            if (result == null || string.IsNullOrWhiteSpace(result.Url))
            {
                logger.LogWarning("[LocalLanPlay] Local service returned success but no m3u8 URL in response body");
                return null;
            }

            result.ResolvedUnderVpn = routeWantsVpn;
            result.ResolvedUnderExit = routeExit;
            logger.LogInformation("[LocalLanPlay] Resolved m3u8 via local service for {StreamUrl}", streamUrl);
            return result;
        }
        catch (Exception ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            // A caller-cancelled /play is not a dead local service. Android
            // surfaces that abort as SocketException 125 / HttpRequestException
            // / TaskCanceledException, which must not fall through to "return
            // null" and invalidate discovery.
            throw ToCallerCancellation(ex, cancellationToken);
        }
        catch (LocalServiceUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException)
        {
            // Our own timeout, not the caller's. The service is often still
            // resolving (it found techydeals' m3u8 after our 20s cutoff, twice).
            // That proves nothing about the stream: remember it as slow so the
            // next attempt waits longer, and check that the service is alive.
            _slowStreams[resolveKey] = DateTimeOffset.UtcNow;
            var alive = await CheckHealthAsync(baseUrl, cancellationToken).ConfigureAwait(false);
            logger.LogInformation(
                "[LocalLanPlay] GET /play for {StreamUrl} exceeded our {Timeout}s timeout (service alive: {Alive}); will retry with a longer timeout",
                streamUrl, callTimeout.TotalSeconds, alive);
            throw new LocalServiceUnavailableException(
                alive || LastHealthStatus is not null
                    ? LocalServiceUnavailableReason.CallTimeout
                    : LocalServiceUnavailableReason.ConnectionFailed,
                $"GET /play exceeded {callTimeout.TotalSeconds:F0}s", ex);
        }
        catch (Exception ex) when (IsConnectionFailure(ex))
        {
            logger.LogInformation(ex, "[LocalLanPlay] Could not connect to local service endpoint {BaseUrl} for {StreamUrl}",
                baseUrl, streamUrl);
            if (LocalServiceNoAnswer.IsNoAnswer(ex))
                RecordConnectionFailure(baseUrl, ex);
            throw new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.ConnectionFailed,
                "Connection to local service failed", ex);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "[LocalLanPlay] Failed to resolve m3u8 via local service endpoint {BaseUrl}. " +
                "Stream URL may be inaccessible or service may be temporarily unavailable.",
                baseUrl);
            throw new LocalServiceUnavailableException(
                LocalServiceUnavailableReason.ConnectionFailed,
                "Local service call failed", ex);
        }
    }

    /// <summary>
    /// True when <paramref name="cancellationToken"/> is cancelled, including
    /// when the HTTP stack reported that abort as a socket error or a
    /// cancelled task instead of <see cref="OperationCanceledException"/>.
    /// A linked-CTS timeout leaves the caller token alone and stays a failure.
    /// </summary>
    private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return true;

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException canceled
                && canceled.CancellationToken.CanBeCanceled
                && canceled.CancellationToken == cancellationToken)
            {
                return true;
            }
        }

        return false;
    }

    private static OperationCanceledException ToCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException canceled && canceled.CancellationToken == cancellationToken)
            throw canceled;

        return new OperationCanceledException("Local service call was cancelled.", exception, cancellationToken);
    }

    public Task<string?> GetServiceBaseUrlAsync(CancellationToken cancellationToken = default) =>
        ResolveServiceBaseUrlAsync(cancellationToken);

    private void ApplyDohHeaders(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(connection?.Id))
            request.Headers.TryAddWithoutValidation(LocalServiceConnection.HeaderName, connection.Id);

        if (connection is { WantsVpn: false })
            request.Headers.TryAddWithoutValidation(LocalServiceConnection.VpnHeaderName, "0");

        if (dnsPreferences is null)
            return;

        var enabled = dnsPreferences.LoadDnsOverHttpsFallbackEnabled();
        request.Headers.TryAddWithoutValidation("X-Vardy-Doh", enabled ? "1" : "0");
        if (!enabled)
            return;

        var resolver = dnsEndpoint?.Address?.ToString();
        if (!string.IsNullOrWhiteSpace(resolver))
            request.Headers.TryAddWithoutValidation("X-Vardy-Doh-Resolver", resolver);
    }

    /// <summary>
    /// Opt-in scrape-health context for LocalService. Skipped when the user has not
    /// enabled data collection, when LS lacks <c>scrape.health</c>, or when match
    /// / API context is missing.
    /// </summary>
    private void ApplyScrapeHealthHeaders(HttpRequestMessage request)
    {
        if (streamHealthDataCollection?.LoadStreamHealthDataCollectionEnabled() != true)
            return;

        if (!_cachedCapabilities.Any(c =>
                string.Equals(c, "scrape.health", StringComparison.OrdinalIgnoreCase)))
            return;

        var game = selectionState?.CurrentGame;
        var apiBase = apiSettings?.Value.HeadlessBaseUrl?.Trim().TrimEnd('/');
        if (game is null
            || string.IsNullOrWhiteSpace(apiBase)
            || string.IsNullOrWhiteSpace(game.ApiLeague)
            || string.IsNullOrWhiteSpace(game.Home)
            || string.IsNullOrWhiteSpace(game.Away))
        {
            return;
        }

        request.Headers.TryAddWithoutValidation("X-VP-Api-Base-Url", apiBase);
        request.Headers.TryAddWithoutValidation("X-VP-League", game.ApiLeague.Trim());
        request.Headers.TryAddWithoutValidation("X-VP-Home", game.Home.Trim());
        request.Headers.TryAddWithoutValidation("X-VP-Away", game.Away.Trim());

        var clientOs = clientEnvironment?.ClientOs;
        if (!string.IsNullOrWhiteSpace(clientOs))
            request.Headers.TryAddWithoutValidation("X-VP-Client-Os", clientOs);

        var clientVersion = clientEnvironment?.ClientVersion;
        if (!string.IsNullOrWhiteSpace(clientVersion))
            request.Headers.TryAddWithoutValidation("X-VP-Client-Version", clientVersion);
    }

    /// <summary>
    /// The local service endpoint. The last good endpoint is used even after
    /// its TTL expires (a background probe refreshes it). When none has worked
    /// yet, discovery is tried <c>1 + DiscoveryRetryDelays.Length</c> times with
    /// backoff before giving up, so one missed UDP reply doesn't fail queued work.
    /// </summary>
    private async Task<string?> ResolveServiceBaseUrlAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (localServiceTrust is { } resetTrust)
            {
                if (_mp.Service.ObserveTrustResets(resetTrust.ResetCount))
                {
                    // The user reset trust: whatever endpoint was learned before must be learned afresh.
                    InvalidateDiscoveryCache();
                }
            }

            var url = await LookupServiceBaseUrlOnceAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(url)
                && localServiceTrust is not null
                && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                // New clients (which always have a trust service) are HTTPS-only: never
                // hand out a cleartext LocalService URL, even before a pin and even if
                // one was cached. Tests that do not wire trust may still use HTTP hosts.
                localServiceTrust.NoteRefusal(LocalServiceTls.HttpOnlyMessage);
                InvalidateDiscoveryCache();
                url = null;
            }

            if (!string.IsNullOrWhiteSpace(url) || attempt >= DiscoveryRetryDelays.Length)
            {
                // Said once, then quiet until a service is found again (Client#215).
                _mp.Service.DiscoveryMissing = string.IsNullOrWhiteSpace(url);

                if (!string.IsNullOrWhiteSpace(url)
                    && localServiceTrust is { } known
                    && Uri.TryCreate(url, UriKind.Absolute, out var chosen))
                {
                    known.RememberHost(chosen.Host);
                }

                return url;
            }

            logger.Log(MissingServiceLogLevel, "[LocalLanPlay] Discovery attempt {Attempt} found no local service; retrying in {Delay}s",
                attempt + 1, DiscoveryRetryDelays[attempt].TotalSeconds);
            await DelayAsync(DiscoveryRetryDelays[attempt], cancellationToken).ConfigureAwait(false);
        }
    }

    private LogLevel MissingServiceLogLevel => _mp.Service.DiscoveryMissing ? LogLevel.Debug : LogLevel.Information;

    private async Task<string?> LookupServiceBaseUrlOnceAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var lookup = _endpoints.LookupOrJoin(now, cancellationToken, DiscoverAsync);
        switch (lookup.Kind)
        {
            case EndpointLookupKind.Cached:
                logger.LogDebug("[LocalLanPlay] Using cached service endpoint: {Endpoint} (expires in {TTL}s)",
                    lookup.Url, lookup.Remaining.TotalSeconds);
                return lookup.Url;
            case EndpointLookupKind.Stale:
                logger.LogDebug("[LocalLanPlay] Using last good service endpoint {Endpoint} while discovery refreshes",
                    lookup.Url);
                return lookup.Url;
            case EndpointLookupKind.Backoff:
                logger.LogDebug("[LocalLanPlay] Skipping UDP discovery: previous attempt failed recently (backoff {Remaining:F1}s)",
                    lookup.Remaining.TotalSeconds);
                return null;
            default:
                logger.LogDebug("[LocalLanPlay] Cache miss or expired, performing fresh discovery...");
                var discovered = await lookup.Flight!.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(discovered))
                {
                    logger.LogInformation("[LocalLanPlay] Cached discovered service endpoint: {Endpoint} (TTL: {TTL}s)",
                        discovered, DiscoveryCacheTtl.TotalSeconds);
                }

                return discovered;
        }
    }

    private Task<string?> DiscoverAsync(CancellationToken cancellationToken) =>
        DiscoverOverrideForTests is { } discover
            ? discover(cancellationToken)
            : announcements is not null
                ? DiscoverViaAnnouncementsAsync(announcements, cancellationToken)
                : DiscoverViaUdpAsync(cancellationToken);

    /// <summary>
    /// Discovery through an injected announcement source (headless hosts and conformance runs).
    /// Each announcement goes through the same endpoint and pin policy as a UDP reply.
    /// </summary>
    private async Task<string?> DiscoverViaAnnouncementsAsync(ILocalServiceAnnouncementSource source, CancellationToken cancellationToken)
    {
        IReadOnlyList<LocalServiceAnnouncement> received;
        try
        {
            received = await source.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[LocalLanPlay] Announcement source failed");
            return null;
        }

        foreach (var announcement in received)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(announcement.Json);
            }
            catch (JsonException)
            {
                logger.LogDebug("[LocalLanPlay] Ignored announcement with invalid JSON from {Host}", announcement.Host);
                continue;
            }

            using (doc)
            {
                var url = await ChooseFromAnnouncementAsync(announcement.Host, doc.RootElement, cancellationToken).ConfigureAwait(false);
                if (url is not null)
                {
                    return url;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The endpoint a discovery reply leads to, through the endpoint and pin policy, or null
    /// when the reply is not usable. Records the reply's capabilities when it is.
    /// </summary>
    private async Task<string?> ChooseFromAnnouncementAsync(string host, JsonElement root, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("type", out var typeElement) ||
            !string.Equals(typeElement.GetString(), DiscoveryProtocol.ResponseType, StringComparison.Ordinal))
        {
            logger.LogDebug("[LocalLanPlay] Ignored discovery response with unexpected type from {Host}", host);
            return null;
        }

        if (!root.TryGetProperty("httpPort", out var portElement) || !portElement.TryGetInt32(out var httpPort) ||
            httpPort <= 0)
        {
            logger.LogDebug("[LocalLanPlay] Ignored discovery response without valid httpPort from {Host}", host);
            return null;
        }

        var httpsPort = root.TryGetProperty("httpsPort", out var httpsElement)
            && httpsElement.ValueKind == JsonValueKind.Number
            && httpsElement.TryGetInt32(out var parsedHttpsPort)
            && parsedHttpsPort is > 0 and <= 65535
                ? parsedHttpsPort
                : 0;
        var advertisedSha = root.TryGetProperty("certSha256", out var shaElement)
            && shaElement.ValueKind == JsonValueKind.String
                ? shaElement.GetString()
                : null;
        var instanceId = root.TryGetProperty("instanceId", out var instanceElement)
            && instanceElement.ValueKind == JsonValueKind.String
                ? instanceElement.GetString()
                : null;
        var discoveredUrl = await LocalServiceEndpointPolicy.ChooseAsync(
            host,
            httpPort,
            httpsPort,
            advertisedSha,
            instanceId,
            localServiceTrust,
            ProbeCertificate,
            logger,
            cancellationToken).ConfigureAwait(false);
        if (discoveredUrl is null)
        {
            return null;
        }

        // Only an accepted announcement names the service: a host the pin refused, a cleartext-only
        // reply or a second LAN host that was not chosen never reaches here, so it cannot flip the
        // identity and retire a good harvest. The instance is recorded for the URL just chosen.
        NoteServiceInstance(instanceId);
        ApplyHealthPayload(discoveredUrl, root);
        _capabilitiesCachedAt = DateTimeOffset.UtcNow;
        logger.LogInformation("[LocalLanPlay] Successfully discovered local service endpoint: {Endpoint}", discoveredUrl);
        return discoveredUrl;
    }

    /// <summary>Broadcast destination of the first discovery round (a test seam; production is the limited broadcast).</summary>
    internal IPAddress DiscoveryBroadcastAddress { get; set; } = IPAddress.Broadcast;

    /// <summary>Discovery ports probed by both rounds (a test seam; production is <see cref="DiscoveryProtocol.DiscoveryPorts"/>).</summary>
    internal IReadOnlyList<int>? DiscoveryPortsForTests { get; set; }

    internal async Task<string?> DiscoverViaUdpAsync(CancellationToken cancellationToken)
    {
        try
        {
            logger.LogDebug("[LocalLanPlay] Starting UDP discovery for local service...");

            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.EnableBroadcast = true;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            var probePayload = JsonSerializer.Serialize(new
            {
                type = DiscoveryProtocol.ProbeType,
                version = DiscoveryProtocol.Version
            });

            var bytes = Encoding.UTF8.GetBytes(probePayload);
            IReadOnlyList<int> probePorts = DiscoveryPortsForTests ?? DiscoveryProtocol.DiscoveryPorts;
            logger.LogDebug("[LocalLanPlay] Sending discovery probes to ports: {Ports}", string.Join(",", probePorts));

            foreach (var port in probePorts)
            {
                try
                {
                    var remote = new IPEndPoint(DiscoveryBroadcastAddress, port);
                    await udp.SendAsync(bytes, bytes.Length, remote);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "[LocalLanPlay] Failed to send discovery probe to UDP port {Port}", port);
                }
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DiscoveryTimeout);

            while (!timeoutCts.IsCancellationRequested)
            {
                UdpReceiveResult received;
                try
                {
                    var receiveTask = udp.ReceiveAsync(timeoutCts.Token).AsTask();
                    received = await receiveTask;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var text = Encoding.UTF8.GetString(received.Buffer);
                using var doc = JsonDocument.Parse(text);
                var discoveredUrl = await ChooseFromAnnouncementAsync(
                    received.RemoteEndPoint.Address.ToString(), doc.RootElement, cancellationToken).ConfigureAwait(false);
                if (discoveredUrl is not null)
                {
                    return discoveredUrl;
                }
            }

            // Same-machine fallback. A service on THIS host is invisible to a limited broadcast
            // (and to its own LAN address) from a different network namespace on the same machine:
            // WSL2 mirrored networking is the field case, where the Windows LocalService answers a
            // loopback probe but never the broadcast. Only tried once the broadcast round found
            // nothing, so hosts where broadcast works keep their LAN endpoint. Cost: a silent
            // discovery now takes up to LoopbackDiscoveryTimeout (600 ms) longer on EVERY head (Windows,
            // Android, TV included), on top of the 1200 ms broadcast wait. That only lands when no
            // service answered at all, i.e. the "service not running" path that already waits.
            var loopbackUrl = await DiscoverViaLoopbackAsync(udp, bytes, probePorts, cancellationToken).ConfigureAwait(false);
            if (loopbackUrl is not null)
            {
                return loopbackUrl;
            }

            logger.Log(MissingServiceLogLevel, "[LocalLanPlay] UDP discovery timed out after {Timeout}ms across ports {Ports}. " +
                "Ensure VardyParty.LocalService is running on a machine on your local network.",
                DiscoveryTimeout.TotalMilliseconds, string.Join(",", probePorts));
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw ToCallerCancellation(ex, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[LocalLanPlay] UDP discovery failed with exception. Verify VardyParty.LocalService is installed and running on your network.");
            return null;
        }
    }

    /// <summary>The loopback round only trusts replies that really came from this machine.</summary>
    internal static bool IsSameMachineReply(IPAddress remote) => IPAddress.IsLoopback(remote);

    private static readonly TimeSpan LoopbackDiscoveryTimeout = TimeSpan.FromMilliseconds(600);

    internal async Task<string?> DiscoverViaLoopbackAsync(
        UdpClient udp, byte[] probe, IReadOnlyList<int> ports, CancellationToken cancellationToken)
    {
        foreach (var port in ports)
        {
            try
            {
                await udp.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Loopback, port));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[LocalLanPlay] Failed to send loopback discovery probe to UDP port {Port}", port);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(LoopbackDiscoveryTimeout);
        while (!timeoutCts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(timeoutCts.Token).AsTask();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (SocketException)
            {
                // Windows surfaces an ICMP port-unreachable for a probe nobody answered as a reset on
                // the next receive; the other discovery ports may still reply.
                continue;
            }

            // Same machine only: the socket is bound to IPAddress.Any, so a LAN host answering inside
            // this window must not be accepted through the loopback path.
            if (!IsSameMachineReply(received.RemoteEndPoint.Address))
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(Encoding.UTF8.GetString(received.Buffer));
            }
            catch (JsonException)
            {
                continue; // a stray datagram from a local process must not abort discovery
            }

            using var announcementDoc = doc;
            var url = await ChooseFromAnnouncementAsync(
                received.RemoteEndPoint.Address.ToString(), announcementDoc.RootElement, cancellationToken).ConfigureAwait(false);
            if (url is not null)
            {
                logger.LogInformation("[LocalLanPlay] Found local service on this machine via loopback: {Endpoint}", url);
                return url;
            }
        }

        return null;
    }

    private void InvalidateDiscoveryCache()
    {
        // The endpoint is forgotten: whatever answers next may be a restarted LocalService, so
        // harvests minted before this are no longer valid.
        // Shared: every instance forgets the same endpoint and sees the same new epoch.
        _mp.Service.Forget();
        _cachedCapabilities = [];
        _cachedServiceVersion = null;
        _capabilitiesCachedAt = DateTimeOffset.MinValue;
    }
}
