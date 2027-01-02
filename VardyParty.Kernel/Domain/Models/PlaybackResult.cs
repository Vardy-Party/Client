using System.Text.Json.Serialization;

namespace VardyParty.Kernel;

/// <summary>
/// The reasons a playback session reports when the viewer leaves the player. One place, so the
/// producers (session controller, Android activity) and the consumers (resolution orchestrator)
/// cannot drift apart on a magic string.
/// </summary>
public static class PlaybackCloseReasons
{
    /// <summary>The viewer pressed Back / Stop and the session controller closed the session.</summary>
    public const string UserClosed = "User closed";

    /// <summary>The session controller's close when every stream has been tried and none works.</summary>
    public const string NoWorkingStream = "No working stream right now \u2014 retrying in background";

    /// <summary>
    /// The Android player activity was destroyed without going through the session controller
    /// (system teardown, Home, task removal, the OnBackPressed fallback).
    /// </summary>
    public const string PlayerClosed = "Video player closed";

    /// <summary>
    /// The Android player activity was destroyed by a system recreate (a configuration change such as
    /// uiMode, locale or orientation), not because the viewer left. Deliberately does NOT match
    /// <see cref="PlayerClosed"/> or <see cref="UserClosed"/>, so candidate testing keeps going.
    /// </summary>
    public const string PlayerRecreated = "Video player recreated";

    /// <summary>
    /// The session ended because the local service could not give a verdict
    /// (unreachable, timed out, failed itself). Not a stream failure: the
    /// orchestrator must not report or drop the row.
    /// </summary>
    public const string LocalServiceUnavailable = "Local service unavailable";

    /// <summary>The wording for an infrastructure failure: slow is not unavailable.</summary>
    public static string For(InfrastructureUnavailableException failure) =>
        failure.IsServiceSlow ? LocalServiceSlow : LocalServiceUnavailable;

    /// <summary>The overlay line when Next could not get the next stream's URL.</summary>
    public static string SwitchFailed(InfrastructureUnavailableException failure) =>
        $"Switch failed - {For(failure).ToLowerInvariant()}";

    /// <summary><paramref name="reason"/> with infrastructure wording in front, unless it already has one.</summary>
    public static string Infrastructure(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return LocalServiceUnavailable;

        return reason.StartsWith(LocalServiceUnavailable, StringComparison.OrdinalIgnoreCase)
               || reason.StartsWith(LocalServiceSlow, StringComparison.OrdinalIgnoreCase)
            ? reason
            : $"{LocalServiceUnavailable}: {reason}";
    }

    /// <summary>The local service is up but did not answer in time: slow, not unavailable.</summary>
    public const string LocalServiceSlow = "Local service has not answered yet";

    /// <summary>
    /// The session ended because the stream's CDN could not be reached (connect
    /// refused or timed out, reset, TLS) after the same-stream retries. Not a
    /// stream failure either: never reported, never dropped
    /// (<see cref="CdnReachabilityPolicy"/>).
    /// </summary>
    public const string CdnUnreachable = CdnReachabilityPolicy.RecheckingMessage;

    /// <summary>
    /// The video engine itself cannot run on this machine (Linux: libvlc missing or its
    /// initialisation never finished). Says nothing about any stream: the orchestrator must not
    /// report or drop rows, retry, or keep testing candidates, and the viewer must be told.
    /// </summary>
    public const string PlayerUnavailable = "Video player unavailable";

    /// <summary>The reason an Android player activity reports from OnDestroy.</summary>
    /// <param name="isChangingConfigurations">Activity.IsChangingConfigurations: a recreate, not a departure.</param>
    public static string ForDestroy(bool isChangingConfigurations) => isChangingConfigurations ? PlayerRecreated : PlayerClosed;
}

public class PlaybackResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool IsRecoverable { get; set; }

    /// <summary>The viewer closed the player (Back / Stop). Also true for the Windows and Linux "User closed ..." messages.</summary>
    [JsonIgnore]
    public bool IsUserClosed => (Message ?? string.Empty).Contains(PlaybackCloseReasons.UserClosed, StringComparison.OrdinalIgnoreCase);

    /// <summary>The player window went away without a user close (see <see cref="PlaybackCloseReasons.PlayerClosed"/>).</summary>
    [JsonIgnore]
    public bool IsPlayerClosed => (Message ?? string.Empty).Contains(PlaybackCloseReasons.PlayerClosed, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Nobody is watching any more: the user closed the player, or its window was destroyed.
    /// Candidate testing must stop, there is nothing to fail over to, and the player must not be
    /// relaunched.
    /// </summary>
    [JsonIgnore]
    public bool ViewerLeft => IsUserClosed || IsPlayerClosed;

    /// <summary>
    /// The start or retry failed on infrastructure, not on the stream (see
    /// <see cref="PlaybackCloseReasons.LocalServiceUnavailable"/>), or the CDN could
    /// not be reached (<see cref="IsCdnUnreachable"/>). Either way there is no
    /// verdict on the stream: never report or drop the row.
    /// </summary>
    [JsonIgnore]
    public bool IsLocalServiceUnavailable =>
        (Message ?? string.Empty).Contains(PlaybackCloseReasons.LocalServiceUnavailable, StringComparison.OrdinalIgnoreCase)
        || IsLocalServiceSlow
        || IsCdnUnreachable;

    /// <summary>The fresh resolve timed out on a service that is up (<see cref="PlaybackCloseReasons.LocalServiceSlow"/>).</summary>
    [JsonIgnore]
    public bool IsLocalServiceSlow =>
        (Message ?? string.Empty).Contains(PlaybackCloseReasons.LocalServiceSlow, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The player gave up because the CDN could not be reached (see
    /// <see cref="PlaybackCloseReasons.CdnUnreachable"/>). Never report or drop the row.
    /// </summary>
    [JsonIgnore]
    public bool IsCdnUnreachable =>
        (Message ?? string.Empty).Contains(PlaybackCloseReasons.CdnUnreachable, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The session ended because nothing was left to try. It has then already dealt with what
    /// failed, so the row under the pool index is not to be reported or removed for it (Client#543).
    /// </summary>
    [JsonIgnore]
    public bool IsNothingLeftToTry =>
        (Message ?? string.Empty).Contains(PlaybackCloseReasons.NoWorkingStream, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The video engine cannot run at all (see <see cref="PlaybackCloseReasons.PlayerUnavailable"/>).
    /// A fresh M3U8, another row or another attempt cannot help: stop and tell the viewer.
    /// </summary>
    [JsonIgnore]
    public bool IsPlayerUnavailable =>
        (Message ?? string.Empty).Contains(PlaybackCloseReasons.PlayerUnavailable, StringComparison.OrdinalIgnoreCase);

    public static PlaybackResult Completed(string message, bool recoverable = false) => new()
    {
        Success = false,
        Message = message,
        IsRecoverable = recoverable
    };

    public static PlaybackResult PlayerUnavailable(string detail) => new()
    {
        Success = false,
        Message = $"{PlaybackCloseReasons.PlayerUnavailable}: {detail}",
        IsRecoverable = false
    };

    public static PlaybackResult SuccessResult(string message) => new()
    {
        Success = true,
        Message = message,
        IsRecoverable = true
    };
}
