namespace VardyParty.Playback;

/// <summary>
/// Immutable view of session state for tests, logging, and AI observation.
/// </summary>
public sealed class PlaybackSessionSnapshot
{
    public PlaybackSessionState State { get; init; }
    public long AttachGeneration { get; init; }
    public string? CurrentUrl { get; init; }
    public string? LastGoodUrl { get; init; }

    /// <summary>True while a switch target that never played is being retried.</summary>
    public bool IsRecoveringSwitch { get; init; }
    public bool HasEstablishedPlayback { get; init; }
    public bool IsPreparing { get; init; }
    public bool UsedCachedUrl { get; init; }
    public bool CacheRetryUsed { get; init; }
    public int HealthyStreamCount { get; init; }
    public bool IsBuffering { get; init; }
    public int ConsecutiveDownloadFailures { get; init; }

    /// <summary>A same-stream retry (reload or fresh /play) is in progress.</summary>
    public bool IsRecovering { get; init; }

    /// <summary>
    /// Start-error fresh <c>/play</c> is in flight (never established). Chrome only —
    /// not same-stream recovery; pool actions must still reject an unchanged URL.
    /// </summary>
    public bool IsAwaitingFreshResolve { get; init; }

    /// <summary>The start that is being recovered failed to build its adaptive source (<see cref="PlaybackPolicy.IsManifestCreationFailure"/>).</summary>
    public bool IsManifestCreationFailure { get; init; }

    /// <summary>Same-stream retries used in the current retry window.</summary>
    public int SameStreamRetries { get; init; }

    /// <summary>
    /// The current stream has shown a picture (only tracked when
    /// <see cref="PlaybackSessionController.RequireVideoConfirmation"/> is on).
    /// </summary>
    public bool IsVideoConfirmed { get; init; }
}
