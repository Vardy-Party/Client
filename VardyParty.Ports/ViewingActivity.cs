namespace VardyParty.Ports;

/// <summary>
/// What must not be interrupted: a Find and the playback it leads to. A change that restarts the
/// network path (moving to another VPN server) takes <see cref="TryBeginSwitch"/>, which is refused
/// while anything is viewing; a Find started during a switch waits for it to finish.
/// </summary>
public sealed class ViewingActivity
{
    private readonly object _gate = new();
    private int _viewers;
    private TaskCompletionSource? _switching;

    /// <summary>Raised when the last viewing session ends.</summary>
    public event Action? BecameIdle;

    public bool IsIdle
    {
        get
        {
            lock (_gate)
            {
                return _viewers == 0 && _switching is null;
            }
        }
    }

    /// <summary>Marks a Find (and its playback) as running until the result is disposed.</summary>
    public async Task<IDisposable> BeginViewingAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task switching;
            lock (_gate)
            {
                if (_switching is null)
                {
                    _viewers++;
                    return new Hold(EndViewing);
                }

                switching = _switching.Task;
            }

            await switching.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Null while something is viewing or another switch runs.</summary>
    public IDisposable? TryBeginSwitch()
    {
        lock (_gate)
        {
            if (_viewers > 0 || _switching is not null)
            {
                return null;
            }

            _switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Hold(EndSwitch);
        }
    }

    private void EndViewing()
    {
        bool idle;
        lock (_gate)
        {
            idle = --_viewers == 0;
        }

        if (idle)
        {
            BecameIdle?.Invoke();
        }
    }

    private void EndSwitch()
    {
        TaskCompletionSource? done;
        lock (_gate)
        {
            done = _switching;
            _switching = null;
        }

        done?.TrySetResult();
    }

    private sealed class Hold(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
