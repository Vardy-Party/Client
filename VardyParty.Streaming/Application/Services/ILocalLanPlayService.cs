using VardyParty.Kernel;

namespace VardyParty.Streaming;

public interface ILocalLanPlayService
{
    Task<M3U8Response?> ResolveM3U8UrlAsync(string streamUrl, CancellationToken cancellationToken = default);

    Task<M3U8Response?> ResolveM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        CancellationToken cancellationToken = default);

    Task<M3U8Response?> ResolveM3U8UrlAsync(
        string streamUrl,
        string? playerStreamName,
        string? resolutionStrategy,
        string? source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the discovered local service supports <c>/play?stream=</c> (newer builds only).
    /// </summary>
    Task<bool> SupportsPlayStreamQueryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the discovered local service can share this machine as a compute host
    /// (<c>compute.host</c> in cached <c>/health</c> capabilities, or a non-404
    /// <c>/compute/host/status</c> probe for older builds that already have the route).
    /// </summary>
    Task<bool> SupportsComputeHostAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Package version reported by the discovered LocalService (<c>/health</c> <c>version</c>),
    /// or null if unknown / unavailable.
    /// </summary>
    string? DiscoveredServiceVersion { get; }

    /// <summary>
    /// Refresh discovery/health and return the LocalService package version when available.
    /// </summary>
    Task<string?> GetDiscoveredServiceVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The version the service answers with right now, leaving the cached endpoint and <c>/health</c> payload as
    /// they are: for watching an install while the app keeps using the service. Null when it did not answer.
    /// </summary>
    Task<string?> PeekServiceVersionAsync(CancellationToken cancellationToken = default) =>
        GetDiscoveredServiceVersionAsync(cancellationToken);

    /// <summary>
    /// Forget cached discovery and <c>/health</c> payload so the next probe hits the network.
    /// Call after applying a LocalService package before waiting for the new version.
    /// </summary>
    void InvalidateHealthCache();

    /// <summary>
    /// Forget the cached endpoint and run discovery again, with the same bounded retries as a
    /// normal request. Returns the discovered base URL, or null when nothing answered.
    /// </summary>
    Task<string?> RediscoverAsync(CancellationToken cancellationToken = default)
    {
        InvalidateHealthCache();
        return GetServiceBaseUrlAsync(cancellationToken);
    }

    /// <summary>
    /// Another caller (the VPN calls) got no HTTP answer at all from <paramref name="baseUrl"/>: refused, reset, timed out,
    /// no route. It counts toward the same consecutive-failure rule the play calls use, so a service that moved (new URL) is
    /// rediscovered after a few failures instead of when the cached endpoint expires. Never call it for a TLS or certificate
    /// pin refusal or any HTTP status: those are answers (Client#215). Default: ignored.
    /// </summary>
    void ReportTransportFailure(string baseUrl, Exception? exception)
    {
    }

    /// <summary>
    /// Restarts the app-wide count of unanswered connections, shared by every play client (Client#462), without
    /// anything having answered (the app is back in the foreground). Default: ignored.
    /// </summary>
    void ForgetConnectionFailures()
    {
    }

    /// <summary>The service answered an HTTP request (any status): the endpoint is alive, the failure count restarts. Default: ignored.</summary>
    void ReportServiceResponded()
    {
    }

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>True when this device is paired to a remote compute host.</summary>
    bool UsesRemoteCompute { get; }

    /// <summary>
    /// User-facing fault from the last resolve that used the remote host.
    /// Null when that resolve did not use the relay, or it succeeded.
    /// </summary>
    string? LastRemoteComputeError => null;

    /// <summary>
    /// Base URL of the discovered LAN resolver, using the same discovery cache
    /// as <c>/play</c> and <c>/mp</c>. Null when nothing is on the network.
    /// </summary>
    Task<string?> GetServiceBaseUrlAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The HTTP status code returned by the most recent health check, or null if no check was attempted or connection failed.
    /// </summary>
    System.Net.HttpStatusCode? LastHealthStatus => null;
}
