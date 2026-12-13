using VardyParty.Kernel;

namespace VardyParty.Playback;

/// <summary>
/// Host-supplied <see cref="IMediaEngine"/>. OS players plug attach/stop/metrics
/// in; they must not put recovery policy here.
/// </summary>
public sealed class DelegatingMediaEngine : IMediaEngine
{
    private readonly IMediaEngineObserver? _observer;
    private readonly Action<Exception>? _onObserverFault;
    private int _observerFaultReported;

    /// <param name="observer">Told about every engine fact. Measures only; its exceptions never reach the player.</param>
    /// <param name="onObserverFault">
    /// Called once, the first time <paramref name="observer"/> throws, so a stopped diagnostics
    /// log is noticed. Later faults are swallowed silently.
    /// </param>
    public DelegatingMediaEngine(IMediaEngineObserver? observer = null, Action<Exception>? onObserverFault = null)
    {
        _observer = observer;
        _onObserverFault = onObserverFault;
    }

    public event EventHandler<MediaEngineEvent>? EngineEvent;

    public Func<string, IReadOnlyDictionary<string, string>?, CancellationToken, Task>? AttachHandler { get; set; }

    public Func<CancellationToken, Task>? StopHandler { get; set; }

    public Func<PlaybackMetrics?>? MetricsHandler { get; set; }

    public Task AttachAsync(
        string mediaUrl,
        IReadOnlyDictionary<string, string>? requestHeaders = null,
        CancellationToken cancellationToken = default)
        => AttachHandler?.Invoke(mediaUrl, requestHeaders, cancellationToken) ?? Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken = default)
        => StopHandler?.Invoke(cancellationToken) ?? Task.CompletedTask;

    public PlaybackMetrics? GetCurrentMetrics() => MetricsHandler?.Invoke();

    public void Raise(MediaEngineEvent engineEvent)
    {
        NotifyObserver(engineEvent);
        EngineEvent?.Invoke(this, engineEvent);
    }

    private void NotifyObserver(MediaEngineEvent engineEvent)
    {
        if (_observer is null)
        {
            return;
        }

        // Measure only; a diagnostics fault must never reach the player.
        try
        {
            _observer.OnEngineEvent(engineEvent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _observerFaultReported, 1) != 0)
            {
                return;
            }

            try
            {
                _onObserverFault?.Invoke(ex);
            }
            catch (Exception reportFault) when (reportFault is not OutOfMemoryException)
            {
                // The fault report is itself diagnostics: it must not reach the player either.
            }
        }
    }
}
