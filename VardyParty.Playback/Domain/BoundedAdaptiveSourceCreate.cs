using System.Diagnostics;

namespace VardyParty.Playback;

public enum AdaptiveSourceCreateStatus
{
    /// <summary>The factory returned a source in time.</summary>
    Created,

    /// <summary>The factory threw (for example an HTTP failure or a ManifestParseFailure).</summary>
    Faulted,

    /// <summary>The factory did not finish inside the budget; it was cancelled and abandoned.</summary>
    TimedOut,

    /// <summary>The caller cancelled, or a newer switch made this attach stale.</summary>
    Cancelled
}

public sealed record AdaptiveSourceCreateOutcome<T>(AdaptiveSourceCreateStatus Status, T? Value, Exception? Error)
{
    public bool Succeeded => Status == AdaptiveSourceCreateStatus.Created;
}

/// <summary>
/// Runs "build the engine's source for this manifest" under a hard budget. Windows
/// <c>AdaptiveMediaSource.CreateFromStreamAsync</c> downloads the variant and audio playlists
/// itself and has no timeout: a host the machine cannot reach directly (while the managed
/// client reaches it through the VPN exit) never answered, the attach held the switch lock,
/// and every later Next queued behind it ("Next does nothing, no video").
/// <para>
/// Whatever the factory does (finish, throw, hang, block its thread, finish late), this returns
/// within <paramref name="timeout"/>, so the caller can always release its lock and let the
/// next switch run. A source that completes after the budget is handed to
/// <paramref name="disposeLate"/> so it is not leaked.
/// </para>
/// </summary>
public static class BoundedAdaptiveSourceCreate
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);

    public static async Task<AdaptiveSourceCreateOutcome<T>> RunAsync<T>(
        Func<CancellationToken, Task<T>> create,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<bool>? isStale = null,
        Action<T>? disposeLate = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(create);

        if (cancellationToken.IsCancellationRequested || isStale?.Invoke() == true)
            return new(AdaptiveSourceCreateStatus.Cancelled, default, null);

        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Task.Run: a factory that blocks its calling thread (a sync cookie store, sync-over-async)
        // must not block this method.
        var work = Task.Run(() => create(attemptCts.Token));

        var cancelSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelSignal.TrySetResult());
        var poll = pollInterval ?? DefaultPollInterval;
        var clock = Stopwatch.StartNew();

        while (!work.IsCompleted)
        {
            if (cancellationToken.IsCancellationRequested || isStale?.Invoke() == true)
                return Abandon(AdaptiveSourceCreateStatus.Cancelled);

            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return Abandon(AdaptiveSourceCreateStatus.TimedOut);

            using var sliceCts = new CancellationTokenSource();
            var slice = remaining < poll ? remaining : poll;
            try
            {
                await Task.WhenAny(work, cancelSignal.Task, Task.Delay(slice, sliceCts.Token)).ConfigureAwait(false);
            }
            finally
            {
                sliceCts.Cancel();
            }
        }

        try
        {
            var value = await work.ConfigureAwait(false);
            attemptCts.Dispose();
            return new(AdaptiveSourceCreateStatus.Created, value, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            attemptCts.Dispose();
            return new(AdaptiveSourceCreateStatus.Cancelled, default, null);
        }
        catch (Exception ex)
        {
            attemptCts.Dispose();
            return new(AdaptiveSourceCreateStatus.Faulted, default, ex);
        }

        AdaptiveSourceCreateOutcome<T> Abandon(AdaptiveSourceCreateStatus status)
        {
            try { attemptCts.Cancel(); } catch { /* callbacks must not break the outcome */ }

            _ = work.ContinueWith(
                finished =>
                {
                    try
                    {
                        if (finished.Status == TaskStatus.RanToCompletion)
                            disposeLate?.Invoke(finished.Result);
                        else
                            _ = finished.Exception; // observe: an abandoned failure is not unobserved
                    }
                    catch
                    {
                        // Disposal of a late source is best effort.
                    }
                    finally
                    {
                        try { attemptCts.Dispose(); } catch { }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return new(status, default, null);
        }
    }
}
