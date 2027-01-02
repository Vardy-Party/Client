using VardyParty.Kernel;

namespace VardyParty.Streaming;

/// <summary>Why the local service could not answer. None of these say anything about the stream.</summary>
public enum LocalServiceUnavailableReason
{
    /// <summary>UDP discovery found no service and no endpoint has worked yet.</summary>
    EndpointUnknown,

    /// <summary>
    /// Our own call timeout ran out. The service may still be resolving: at
    /// 16:49:54 UK time on 31 Oct 2026 it found the m3u8 after the 20s client
    /// timeout, twice.
    /// </summary>
    CallTimeout,

    /// <summary>The TCP connection to the local service failed.</summary>
    ConnectionFailed,

    /// <summary>
    /// The service answered with its own error (HTTP 5xx, or an NDJSON
    /// <c>error</c> line with a 5xx status) on <c>/mp</c>. Its Chrome or plugin
    /// failed; that says nothing about the stream. A 404 "M3U8 not captured"
    /// is still the stream's verdict.
    /// </summary>
    ServiceError,

    /// <summary>
    /// <c>/mp rejected: V2/MP scrape disabled</c> (HTTP 503 from LocalService
    /// when its MP gate is off). The row is unavailable here, not dead. The
    /// client does not try to re-enable V2/MP and does not retry at once.
    /// </summary>
    V2Disabled,

    /// <summary>
    /// The service refused our token (401) or role (403). A sign-in problem,
    /// not a dead stream.
    /// </summary>
    Unauthorized,

    /// <summary>
    /// The service ran, but the stream's CDN could not be reached from it:
    /// page navigation timed out (504), or a Chromium connect, reset, timeout
    /// or TLS error on the page or on media requests
    /// (<see cref="LocalServicePlayFailure"/>). Deferred and rechecked after a
    /// back-off, never reported (<see cref="CdnReachabilityPolicy"/>).
    /// NAME_NOT_RESOLVED is not this: it stays dead.
    /// </summary>
    CdnUnreachable,

    /// <summary>
    /// The service answered 503 because this Client wants VPN and the service has no live exit
    /// (<see cref="LocalServicePlayFailure.TryDescribeVpnRefusal"/>). The service and the stream
    /// are both fine; nothing about the row is known, so it is deferred, not dead, not tested.
    /// </summary>
    VpnRefused,

    /// <summary>
    /// The service answered a retryable 503 (<c>Retry-After</c>, <c>retryable</c> or <c>browserReady=false</c>):
    /// it is starting (its browser is still installing). Retried after the header delay, then deferred.
    /// </summary>
    NotReady
}

/// <summary>
/// An infrastructure failure (local service unreachable, discovery miss, our
/// timeout), not a stream failure. Resolvers must never mark the stream Failed
/// or report it to the crowd-health API because of this; queue or retry it.
/// <see cref="LocalLanPlayService"/> throws it, and a <c>null</c> response still
/// means the service answered that the stream has no m3u8.
/// </summary>
public sealed class LocalServiceUnavailableException(
    LocalServiceUnavailableReason reason,
    string message,
    Exception? innerException = null) : InfrastructureUnavailableException(message, innerException)
{
    public LocalServiceUnavailableReason Reason { get; } = reason;

    /// <summary>
    /// The answer came from a finished <c>/mp</c> harvest that is still reused for its
    /// page, so asking again at once would only replay it. Not retried in place: the
    /// row is Deferred and the orchestrator's re-queue asks again later.
    /// </summary>
    public bool FromFinishedHarvest { get; init; }

    /// <summary>
    /// The search was reported as running (progress lines) until LocalService's time limit or ours ran
    /// out. It is slow, and asking for it again would only run the whole wait again (Client#553).
    /// </summary>
    public bool SearchRanOut { get; init; }

    /// <summary>For <see cref="LocalServiceUnavailableReason.NotReady"/>: how long the service asked us to wait.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>For <see cref="LocalServiceUnavailableReason.VpnRefused"/>: the refusal with its viewer wording.</summary>
    public VpnRefusal? VpnRefusal { get; init; }

    public override bool IsServiceSlow => Reason == LocalServiceUnavailableReason.CallTimeout;

    /// <summary>
    /// MP-disabled and auth rejections do not clear up in seconds. Nor does an
    /// unreachable CDN: that row waits for the minutes-long recheck instead.
    /// </summary>
    public override bool IsRetryable =>
        !FromFinishedHarvest
        && !SearchRanOut
        && Reason is not (LocalServiceUnavailableReason.V2Disabled
            or LocalServiceUnavailableReason.Unauthorized
            or LocalServiceUnavailableReason.CdnUnreachable
            or LocalServiceUnavailableReason.VpnRefused);
}