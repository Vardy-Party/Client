namespace VardyParty.Playback;

/// <summary>
/// The one place a head builds its <see cref="DelegatingMediaEngine"/> with the diagnostics sampler
/// as observer, so Windows and Android TV hand the engine the same way and a head cannot forget the
/// sampler without saying so.
/// </summary>
public static class PlaybackDiagnostics
{
    /// <param name="services">The head's container; null when it is not ready yet.</param>
    /// <param name="onObserverFault">Called once if the sampler ever throws (the <c>[PlayDiag]</c> log may have stopped).</param>
    /// <param name="onSamplerMissing">Called once now when no sampler could be resolved, so a silent log is noticed.</param>
    public static DelegatingMediaEngine CreateEngine(
        IServiceProvider? services,
        Action<Exception>? onObserverFault,
        Action? onSamplerMissing = null)
    {
        PlaybackDiagnosticsSampler? sampler = null;
        try
        {
            sampler = services?.GetService(typeof(PlaybackDiagnosticsSampler)) as PlaybackDiagnosticsSampler;
        }
        catch (Exception ex)
        {
            onObserverFault?.Invoke(ex);
        }

        if (sampler is null)
        {
            onSamplerMissing?.Invoke();
        }

        return new DelegatingMediaEngine(sampler, onObserverFault);
    }
}
