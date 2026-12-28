using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Marks a Find, and the playback it leads to, as <see cref="ViewingActivity"/>, so nothing
/// restarts the network path under it. Every head starts streams through here.
/// </summary>
public sealed class ViewingAwareStreamResolutionOrchestrator(
    IStreamResolutionOrchestrator inner,
    ViewingActivity activity) : IStreamResolutionOrchestrator
{
    public IObservable<StreamResolutionProgress> ProgressUpdated => inner.ProgressUpdated;

    public async Task<StreamResolutionOutcome> StartAsync(
        Game game,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken = default)
    {
        using var viewing = await activity.BeginViewingAsync(cancellationToken).ConfigureAwait(false);
        return await inner.StartAsync(game, launcher, cancellationToken).ConfigureAwait(false);
    }

    public Task ReportCurrentStreamAsBadAsync(string? reason = null, CancellationToken cancellationToken = default) =>
        inner.ReportCurrentStreamAsBadAsync(reason, cancellationToken);

    public void Reset() => inner.Reset();
}
