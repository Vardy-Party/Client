namespace VardyParty.Playback;

public static partial class PlaybackPolicy
{
    /// <summary>
    /// How much loading or stalled time a stream that has shown a picture gets before it is left
    /// for another.
    /// </summary>
    public static readonly TimeSpan StallSwitchLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The limit until the attached stream has shown a picture: a server can take seconds for each
    /// connection through a VPN exit. Under the Windows 20s start failsafe, so a stream that never
    /// starts is still left as slow rather than failed.
    /// </summary>
    public static readonly TimeSpan FirstLoadLimit = TimeSpan.FromSeconds(18);

    /// <summary>The stalled time is added up over this long, so a stream that crawls with brief bursts of picture is caught.</summary>
    public static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(30);

    /// <summary>The most one check can add, so a suspended app is not counted as stalled time.</summary>
    public static readonly TimeSpan StallCheckMaxGap = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a switch away from a slow stream has to attach something else before the
    /// session gives up on it and times the stream on screen again.
    /// </summary>
    public static readonly TimeSpan SlowSwitchRearmDelay = TimeSpan.FromSeconds(20);

    public const string TooSlowReason = "Stream too slow";
}
