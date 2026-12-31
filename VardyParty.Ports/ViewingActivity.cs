namespace VardyParty.Ports;

/// <summary>
/// Searches and playback. A change that restarts the network path (moving to another VPN server) takes
/// <see cref="TryBeginSwitch"/>, which only an open player refuses (Client#456); a search is stopped and
/// run again instead. A search or a player started during a switch waits for it to finish.
/// </summary>
public sealed class ViewingActivity
{
    private readonly object _gate = new();
    private int _searches;
    private int _players;
    private TaskCompletionSource? _switching;

    /// <summary>Raised when the last playback ends, and when the last search ends with nothing playing.</summary>
    public event Action? BecameIdle;

    public bool IsIdle
    {
        get
        {
            lock (_gate)
            {
                return _searches == 0 && _players == 0 && _switching is null;
            }
        }
    }

    /// <summary>A Find runs (it may also be playing).</summary>
    public bool IsSearching
    {
        get
        {
            lock (_gate)
            {
                return _searches > 0;
            }
        }
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
            {
                return _players > 0;
            }
        }
    }

    public bool IsSwitching
    {
        get
        {
            lock (_gate)
            {
                return _switching is not null;
            }
        }
    }

    /// <summary>Marks a Find (and its playback) as running until the result is disposed.</summary>
    public Task<IDisposable> BeginViewingAsync(CancellationToken cancellationToken = default) =>
        BeginAsync(() => _searches++, EndViewing, cancellationToken);

    /// <summary>Marks the player as open until the result is disposed.</summary>
    public Task<IDisposable> BeginPlayingAsync(CancellationToken cancellationToken = default) =>
        BeginAsync(() => _players++, EndPlaying, cancellationToken);

    /// <summary>Null while something is playing or another switch runs.</summary>
    public IDisposable? TryBeginSwitch()
    {
        lock (_gate)
        {
            if (_players > 0 || _switching is not null)
            {
                return null;
            }

            _switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new Hold(EndSwitch);
        }
    }

    private async Task<IDisposable> BeginAsync(Action count, Action end, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task switching;
            lock (_gate)
            {
                if (_switching is null)
                {
                    count();
                    return new Hold(end);
                }

                switching = _switching.Task;
            }

            await switching.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void EndViewing()
    {
        bool idle;
        lock (_gate)
        {
            idle = --_searches == 0 && _players == 0;
        }

        if (idle)
        {
            BecameIdle?.Invoke();
        }
    }

    private void EndPlaying()
    {
        bool idle;
        lock (_gate)
        {
            idle = --_players == 0;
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
