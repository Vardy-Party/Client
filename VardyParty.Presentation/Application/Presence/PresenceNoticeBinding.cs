namespace VardyParty.Presentation;

/// <summary>
/// The glue every player host uses for join and leave notices: the host says
/// how to show a line of text (null hides it) and how to get onto its UI
/// thread, and disposes this when the player closes.
/// </summary>
public sealed class PresenceNoticeBinding : IDisposable
{
    private readonly PresenceNoticeFeed _feed;
    private readonly Action<string?> _show;
    private readonly Action<Action> _runOnUi;
    private bool _disposed;

    public PresenceNoticeBinding(PresenceNoticeFeed feed, Action<string?> show, Action<Action> runOnUi)
    {
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _show = show ?? throw new ArgumentNullException(nameof(show));
        _runOnUi = runOnUi ?? throw new ArgumentNullException(nameof(runOnUi));
        _feed.Changed += OnChanged;
        OnChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        _feed.Changed -= OnChanged;
    }

    // Re-read the feed on the UI thread: two racing changes settle on the latest.
    private void OnChanged() => _runOnUi(() =>
    {
        if (!_disposed)
        {
            _show(_feed.Current);
        }
    });
}
