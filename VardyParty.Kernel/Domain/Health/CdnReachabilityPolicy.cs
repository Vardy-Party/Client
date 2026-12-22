using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

namespace VardyParty.Kernel;

/// <summary>
/// Why a stream is deferred instead of resolved. Neither reason says anything
/// about the stream itself, so neither is ever reported to the health API.
/// </summary>
public enum StreamDeferReason
{
    /// <summary>Not deferred.</summary>
    None,

    /// <summary>The local service did not answer (unreachable, timed out, failed itself). Retryable: asking again can succeed.</summary>
    LocalService,

    /// <summary>
    /// The CDN host could not be reached from this network: connect timeout,
    /// connection refused or reset, or a TLS failure to the host. During the
    /// MSI IP block (19:02 to 19:44 UK time on 31 Oct 2026) 27 lshls rows plus
    /// durrfity, 643t8a, nothintd and instreams were marked dead for this and
    /// all came back Healthy after 19:52. See <see cref="CdnReachabilityPolicy"/>.
    /// </summary>
    CdnUnreachable,

    /// <summary>
    /// The local service refused the call because this Client wants VPN but the service has no
    /// live exit for it (503 "vpn exit is offline" / "no vpn profile on this local-service").
    /// The service is fine and so is the stream: nothing is known about the row. Never a
    /// verdict, never counted as tested, never reported or dropped; the walk stops at the first.
    /// </summary>
    VpnRefused,

    /// <summary>
    /// The local service is up but not ready: it answered a retryable 503 (its browser is still installing)
    /// or <c>/health</c> says <c>browserReady=false</c>. Nothing is known about the row; it is asked again
    /// after the service's <c>Retry-After</c>, never failed, reported or dropped.
    /// </summary>
    ServiceNotReady,

    /// <summary>
    /// The local service answered and said no, and asking again cannot change it: the v2 plugin is
    /// not registered / disabled, or the Client is not authorised. Never a verdict on the stream.
    /// Unlike <see cref="LocalService"/> (restarting, timed out, 5xx) it is not retryable, which is
    /// what lets the live asks stop instead of polling to the end of the match.
    /// </summary>
    LocalServiceRefused,
}

/// <summary>
/// "CDN unreachable" is never "dead". A host we cannot connect to (timeout,
/// refused, reset, TLS) is a network problem on our side or a temporary block,
/// so the row is deferred and rechecked after a back-off, never reported as
/// failed and never dropped.
/// <para>
/// Still dead (reported, dropped): HTTP 404/410 on the manifest
/// (<see cref="StreamHealthStatus.ManifestNotFound"/>), "M3U8 not Found" from
/// the local service, decoy or non-video segments
/// (<see cref="StreamHealthStatus.SegmentUnreachable"/>), and DNS
/// NAME_NOT_RESOLVED (<see cref="StreamHealthStatus.HostNotResolved"/>). DNS stays
/// dead by choice: a name that does not resolve is almost always a retired
/// or fake host, and keeping it would recheck it all game.
/// </para>
/// </summary>
public static class CdnReachabilityPolicy
{
    /// <summary>The status and error text shown for a CDN-deferred row.</summary>
    public const string RecheckingMessage = "CDN unreachable, rechecking";

    /// <summary>Back-off between rechecks: 2 min, then 5 min, then every 10 min.</summary>
    public static readonly IReadOnlyList<TimeSpan> RecheckDelays =
    [
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10)
    ];

    /// <summary>
    /// How long after kick-off a game still counts as live for rechecks when
    /// the snapshot does not say it has finished (extra time, penalties, a
    /// late kick-off).
    /// </summary>
    public static readonly TimeSpan MaxLiveWindow = TimeSpan.FromHours(4);

    /// <summary>
    /// The short recheck wait while the viewer has no backup stream (Jon, 13 Nov 2026: "Use a
    /// shorter first CDN recheck while there's no backup"; extended to a bounded burst on
    /// 2 Dec 2026, Jon: "Option B - bounded 30s burst then ladder", see
    /// <see cref="NoBackupBurstAttempts"/>). 30s: long enough for the transient causes
    /// (a connection reset, a TLS or routing blip, a CDN edge restarting) to clear, and the
    /// same order as the other waits a viewer already sits through (rule 7's 30s). The risk
    /// Jon accepted: the 2-minute first recheck was chosen after the 31 Oct 2026 IP block,
    /// so rechecking sooner could keep a block alive or trip another one; the bound caps
    /// that to <see cref="NoBackupBurstAttempts"/> extra requests per deferred row.
    /// </summary>
    public static readonly TimeSpan FirstRecheckWithoutBackup = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many consecutive rechecks (attempts 0 to 4, 2.5 minutes in all) wait
    /// <see cref="FirstRecheckWithoutBackup"/> while the viewer has no backup stream. After
    /// that burst the 2/5/10-minute <see cref="RecheckDelays"/> ladder applies even with no
    /// backup, so a persistent IP block is not hammered every 30s for the whole live window.
    /// </summary>
    public const int NoBackupBurstAttempts = 5;

    /// <summary>The delay before recheck number <paramref name="attempt"/> (0-based).</summary>
    public static TimeSpan RecheckDelay(int attempt) =>
        RecheckDelays[Math.Clamp(attempt, 0, RecheckDelays.Count - 1)];

    /// <summary>
    /// The delay before recheck number <paramref name="attempt"/> (0-based).
    /// While <paramref name="noBackup"/> (fewer than two playable streams), the first
    /// <see cref="NoBackupBurstAttempts"/> attempts use <see cref="FirstRecheckWithoutBackup"/>
    /// so a page that only becomes reachable around kickoff is not parked on the 5/10-minute
    /// ladder; later attempts climb <see cref="RecheckDelays"/> from its first step (2 min)
    /// even without a backup. Once a backup exists, the plain <see cref="RecheckDelays"/>
    /// back-off applies by attempt number (IP-block caution).
    /// </summary>
    public static TimeSpan RecheckDelay(int attempt, bool noBackup)
    {
        if (!noBackup)
            return RecheckDelay(attempt);

        return attempt < NoBackupBurstAttempts
            ? FirstRecheckWithoutBackup
            : RecheckDelay(attempt - NoBackupBurstAttempts);
    }

    /// <summary>
    /// Keep rechecking while the game is live: not finished and within
    /// <see cref="MaxLiveWindow"/> of kick-off. A game with no start time keeps
    /// rechecking until the session ends.
    /// </summary>
    public static bool ShouldKeepRechecking(Game? game, DateTime utcNow)
    {
        if (game is null)
            return true;
        if (game.IsFinished)
            return false;
        if (game.Start == default)
            return true;

        var startUtc = game.Start.Kind == DateTimeKind.Utc ? game.Start : game.Start.ToUniversalTime();
        return utcNow <= startUtc + MaxLiveWindow;
    }

    /// <summary>
    /// Health statuses that mean "could not reach the CDN", not "the stream is
    /// dead". <see cref="StreamHealthStatus.ManifestUnreachable"/> (manifest 403,
    /// 5xx, or a transport failure we could not classify) is included: it never
    /// proved the playlist is gone.
    /// </summary>
    public static bool IsCdnUnreachable(StreamHealthStatus status) =>
        status is StreamHealthStatus.CdnUnreachable or StreamHealthStatus.ManifestUnreachable;

    /// <summary>
    /// Manifest HTTP answer: 404/410 is dead (<see cref="StreamHealthStatus.ManifestNotFound"/>);
    /// any other non-2xx is <see cref="StreamHealthStatus.ManifestUnreachable"/> (deferred).
    /// </summary>
    public static StreamHealthStatus ClassifyManifestHttpStatus(int statusCode) => statusCode switch
    {
        >= 200 and < 300 => StreamHealthStatus.Healthy,
        404 or 410 => StreamHealthStatus.ManifestNotFound,
        _ => StreamHealthStatus.ManifestUnreachable
    };

    private static readonly string[] DnsMarkers =
    [
        "unable to resolve host",
        "unknownhostexception",
        "no such host",
        "name or service not known",
        "name not resolved",
        "name_not_resolved",
        "nodename nor servname",
        "no address associated with hostname"
    ];

    private static readonly string[] ConnectMarkers =
    [
        "connection refused",
        "econnrefused",
        "actively refused",
        "connection timed out",
        "etimedout",
        "connect timed out",
        "sockettimeoutexception",
        "connection reset",
        "econnreset",
        "forcibly closed",
        "connection aborted",
        "no route to host",
        "network is unreachable",
        "host is unreachable",
        "failed to connect",
        "unable to connect",
        "connectexception",
        "ssl handshake",
        "sslhandshakeexception",
        "sslexception",
        "the ssl connection could not be established",
        "certificate",
        "handshake"
    ];

    /// <summary>True when the text names a DNS failure (kept dead).</summary>
    public static bool MentionsHostNotResolved(string? text) => ContainsAny(text, DnsMarkers);

    /// <summary>
    /// Key under which the connect layer records, in <see cref="Exception.Data"/>, the node address it was connecting to when
    /// the attempt failed (Client#217): a connect that waits ~10 s and is cancelled names only the host, and an IP block by one
    /// CDN node is only recognisable with the address in the log.
    /// </summary>
    public const string ConnectAddressDataKey = "VardyParty.ConnectAddress";

    /// <summary>
    /// The node addresses recorded by the connect layer anywhere in the exception chain, distinct, in the order met, joined by
    /// ", " (at most <see cref="MaxLoggedConnectAddresses"/>), or null. A dual-stack failure holds one branch per family and the
    /// branch that failed first is not necessarily the blocking node, so all of them are named.
    /// </summary>
    public static string? ConnectAddressOf(Exception? exception)
    {
        var found = new List<string>();
        CollectConnectAddresses(exception, found, 0);
        return found.Count == 0 ? null : string.Join(", ", found);
    }

    /// <summary>How many distinct node addresses one log line names.</summary>
    public const int MaxLoggedConnectAddresses = 4;

    private static void CollectConnectAddresses(Exception? exception, List<string> found, int depth)
    {
        for (var e = exception; e != null && depth < 16; e = e.InnerException, depth++)
        {
            if (e.Data.Contains(ConnectAddressDataKey)
                && e.Data[ConnectAddressDataKey] is string address
                && found.Count < MaxLoggedConnectAddresses
                && !found.Contains(address))
            {
                found.Add(address);
            }

            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    CollectConnectAddresses(inner, found, depth + 1);
                }
            }
        }
    }

    /// <summary>True when the text names a connect, reset, timeout or TLS failure (and not DNS).</summary>
    public static bool MentionsConnectFailure(string? text) =>
        !MentionsHostNotResolved(text) && ContainsAny(text, ConnectMarkers);

    /// <summary>
    /// Classifies an exception from an HTTP call to a CDN host.
    /// <list type="bullet">
    /// <item>DNS failure: <see cref="StreamHealthStatus.HostNotResolved"/> (dead).</item>
    /// <item>Connect failure, refused, reset, timeout, TLS, broken transport:
    /// <see cref="StreamHealthStatus.CdnUnreachable"/> (deferred).</item>
    /// <item>Anything else, or the caller cancelled: <c>null</c> (the caller keeps its own status).</item>
    /// </list>
    /// </summary>
    public static StreamHealthStatus? ClassifyTransportFailure(Exception? exception, CancellationToken callerToken = default)
    {
        if (exception is null || callerToken.IsCancellationRequested)
            return null;

        var chain = new List<Exception>();
        for (var e = exception; e != null && chain.Count < 8; e = e.InnerException)
            chain.Add(e);

        foreach (var e in chain)
        {
            if (e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
                return StreamHealthStatus.HostNotResolved;
            if (e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData })
                return StreamHealthStatus.HostNotResolved;
            if (MentionsHostNotResolved(e.Message) || MentionsHostNotResolved(e.GetType().Name))
                return StreamHealthStatus.HostNotResolved;
        }

        foreach (var e in chain)
        {
            switch (e)
            {
                case HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError
                        or HttpRequestError.SecureConnectionError
                        or HttpRequestError.ProxyTunnelError
                        or HttpRequestError.ResponseEnded
                }:
                case SocketException:
                case AuthenticationException:
                case TimeoutException:
                case OperationCanceledException:
                case IOException:
                    return StreamHealthStatus.CdnUnreachable;
            }

            if (MentionsConnectFailure(e.Message) || MentionsConnectFailure(e.GetType().Name))
                return StreamHealthStatus.CdnUnreachable;
        }

        return null;
    }

    private static readonly string[] ChromiumConnectErrors =
    [
        "net::err_connection_timed_out",
        "net::err_connection_refused",
        "net::err_connection_reset",
        "net::err_connection_closed",
        "net::err_connection_aborted",
        "net::err_connection_failed",
        "net::err_empty_response",
        "net::err_timed_out",
        "net::err_address_unreachable",
        "net::err_network_access_denied",
        "net::err_tunnel_connection_failed",
        "net::err_proxy_connection_failed",
        "net::err_internet_disconnected",
        "net::err_network_changed",
        "net::err_ssl_",
        "net::err_cert_",
        "net::err_bad_ssl_client_auth_cert"
    ];

    /// <summary>
    /// A Chromium (LocalService browser) network error that means the host
    /// could not be reached: connection timed out, refused, reset, closed, TLS.
    /// Never <c>net::ERR_NAME_NOT_RESOLVED</c>, which stays dead.
    /// </summary>
    public static bool IsChromiumCdnUnreachable(string? errorText)
    {
        if (string.IsNullOrWhiteSpace(errorText))
            return false;
        if (errorText.Contains("net::err_name_not_resolved", StringComparison.OrdinalIgnoreCase))
            return ContainsAny(errorText.Replace("net::ERR_NAME_NOT_RESOLVED", string.Empty, StringComparison.OrdinalIgnoreCase), ChromiumConnectErrors);
        return ContainsAny(errorText, ChromiumConnectErrors);
    }

    private static bool ContainsAny(string? text, string[] markers)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
