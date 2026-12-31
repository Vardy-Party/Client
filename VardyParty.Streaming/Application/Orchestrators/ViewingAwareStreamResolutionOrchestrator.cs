using VardyParty.Kernel;
using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Marks a Find, and the playback it leads to, as <see cref="ViewingActivity"/>. Every head starts
/// streams through here.
/// <para>
/// Client#456: when the exit changes while the Find has no player open, it is stopped and run again, so
/// its links are asked for and its streams tested through the new exit. An open player is left alone.
/// </para>
/// </summary>
public sealed class ViewingAwareStreamResolutionOrchestrator(
    IStreamResolutionOrchestrator inner,
    ViewingActivity activity,
    LocalServiceConnection? connection = null) : IStreamResolutionOrchestrator
{
    public IObservable<StreamResolutionProgress> ProgressUpdated => inner.ProgressUpdated;

    public async Task<StreamResolutionOutcome> StartAsync(
        Game game,
        IPlaybackLauncher launcher,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            using var searching = await activity.BeginSearchingAsync(cancellationToken).ConfigureAwait(false);
            await using var search = new Search(activity, connection, launcher, cancellationToken);
            try
            {
                var outcome = await inner.StartAsync(game, search, search.Token).ConfigureAwait(false);
                if (!search.Stale || cancellationToken.IsCancellationRequested)
                {
                    return outcome;
                }
            }
            catch (OperationCanceledException) when (search.Stale && !cancellationToken.IsCancellationRequested)
            {
                // Stopped for the new exit: run it again.
            }
        }
    }

    public Task ReportCurrentStreamAsBadAsync(string? reason = null, CancellationToken cancellationToken = default) =>
        inner.ReportCurrentStreamAsBadAsync(reason, cancellationToken);

    public void Reset() => inner.Reset();

    /// <summary>One run of the Find: its launcher, and the token an exit change cancels.</summary>
    private sealed class Search : IPlaybackChainLauncher, IAsyncDisposable
    {
        private readonly ViewingActivity _activity;
        private readonly LocalServiceConnection? _connection;
        private readonly IPlaybackLauncher _launcher;
        private readonly CancellationTokenSource _cts;
        private readonly object _gate = new();
        private bool _open;
        private bool _over;
        private bool _disposed;
        private Task _cancelling = Task.CompletedTask;

        public Search(
            ViewingActivity activity,
            LocalServiceConnection? connection,
            IPlaybackLauncher launcher,
            CancellationToken cancellationToken)
        {
            _activity = activity;
            _connection = connection;
            _launcher = launcher;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = _cts.Token;
            if (connection is not null)
            {
                connection.ExitChanged += Stop;
                connection.RouteBlocked += StopIfSwitching;
            }
        }

        public CancellationToken Token { get; }

        /// <summary>The exit changed under this run while it still had something to find.</summary>
        public bool Stale { get; private set; }

        public event EventHandler<bool>? BufferingStateChanged
        {
            add => _launcher.BufferingStateChanged += value;
            remove => _launcher.BufferingStateChanged -= value;
        }

        public PlaybackMetrics? GetCurrentMetrics() => _launcher.GetCurrentMetrics();

        public Task<IDisposable> BeginChainAsync(CancellationToken cancellationToken) =>
            _activity.BeginPlayingAsync(cancellationToken);

        public async Task<PlaybackResult> PlayVideoAsync(
            string m3u8Url,
            string refererUrl,
            string title,
            Func<Task>? onNextStreamRequested = null,
            string? league = null,
            string? homeTeam = null,
            string? awayTeam = null,
            IReadOnlyDictionary<string, string>? requestHeaders = null)
        {
            using var playing = await _activity.BeginPlayingAsync(Token).ConfigureAwait(false);
            lock (_gate)
            {
                // The link in hand was asked for through the old exit.
                Token.ThrowIfCancellationRequested();
                _open = true;
            }

            try
            {
                var result = await _launcher.PlayVideoAsync(
                    m3u8Url, refererUrl, title, onNextStreamRequested, league, homeTeam, awayTeam, requestHeaders)
                    .ConfigureAwait(false);
                // Said before the player stops counting: a move may start the moment it does.
                if (result is { ViewerLeft: true } or { IsPlayerUnavailable: true })
                {
                    lock (_gate)
                    {
                        _over = true;
                    }
                }

                return result;
            }
            finally
            {
                lock (_gate)
                {
                    _open = false;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_connection is not null)
            {
                _connection.ExitChanged -= Stop;
                _connection.RouteBlocked -= StopIfSwitching;
            }

            Task cancelling;
            lock (_gate)
            {
                _disposed = true;
                cancelling = _cancelling;
            }

            // A callback that threw must not fail a run that is over.
            await cancelling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _cts.Dispose();
        }

        private void StopIfSwitching()
        {
            if (_activity.IsSwitching)
            {
                Stop();
            }
        }

        private void Stop()
        {
            lock (_gate)
            {
                if (_open || _over || _disposed || Stale)
                {
                    return;
                }

                Stale = true;
                // The exit is said under the VPN's locks: none of the search's own code may run here.
                _cancelling = _cts.CancelAsync();
            }
        }
    }
}
