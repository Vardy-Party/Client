using VardyParty.Kernel;

namespace VardyParty.Ports;

/// <summary>
/// Per-call port so stream resolution can start playback without ctor-injecting the player.
/// </summary>
public interface IPlaybackLauncher
{
    event EventHandler<bool>? BufferingStateChanged;

    Task<PlaybackResult> PlayVideoAsync(
        string m3u8Url,
        string refererUrl,
        string title,
        Func<Task>? onNextStreamRequested = null,
        string? league = null,
        string? homeTeam = null,
        string? awayTeam = null,
        IReadOnlyDictionary<string, string>? requestHeaders = null);

    PlaybackMetrics? GetCurrentMetrics();
}

/// <summary>
/// Client#456: a launcher that counts a whole chain of starts, one row after another, as playing, so that
/// nothing moves the exit between a failed start and the next row.
/// </summary>
public interface IPlaybackChainLauncher : IPlaybackLauncher
{
    /// <summary>The chain is running until the result is disposed.</summary>
    Task<IDisposable> BeginChainAsync(CancellationToken cancellationToken);
}
