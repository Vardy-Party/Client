using VardyParty.Catalog;
using VardyParty.Kernel;

namespace VardyParty.Hosting;

/// <summary>
/// Fetches the games when the presence socket announces a saved alias or ignored league
/// (Client#455, API#139). The message is not the only try: while <c>GET /new</c> still reports an
/// older version, or none, it is asked again after each of <see cref="ChangeVersions.RetryDelays"/>,
/// then left to the timed refresh. One fetch at a time: changes announced while one is unanswered
/// share the fetch that follows it, unless it has hung for <see cref="HungAfter"/>.
/// </summary>
public sealed class CatalogChangeFollower(IEnrichedGameService games, ChangeVersions versions, TimeProvider? time = null)
    : IDisposable
{
    /// <summary>A fetch unanswered this long no longer holds back a newer change.</summary>
    public static readonly TimeSpan HungAfter = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _wanted = new(StringComparer.Ordinal); // guarded by _gate, as are the next three
    private bool _following;
    private int _announcements;
    private TaskCompletionSource _newer = new();
    private readonly CancellationTokenSource _stopped = new();

    /// <summary>Returns at once: the socket is never kept waiting for the fetch.</summary>
    public void Announced(IReadOnlyDictionary<string, long> announced)
    {
        TaskCompletionSource wake;
        bool start;
        lock (_gate)
        {
            var newer = false;
            foreach (var kind in ChangeVersions.CatalogKinds)
            {
                if (announced.TryGetValue(kind, out var version)
                    && version > versions.Reported(kind)
                    && (!_following || version > _wanted.GetValueOrDefault(kind)))
                {
                    _wanted[kind] = version;
                    newer = true;
                }
            }

            if (!newer)
            {
                return;
            }

            _announcements++;
            wake = _newer;
            start = !_following;
            _following = true;
        }

        if (start)
        {
            _ = FollowAsync(_stopped.Token);
        }
        else
        {
            wake.TrySetResult();
        }
    }

    public void Dispose() => _stopped.Cancel();

    private async Task FollowAsync(CancellationToken stopped)
    {
        var attempt = 0;
        while (!stopped.IsCancellationRequested)
        {
            int seen;
            Task newer;
            lock (_gate)
            {
                seen = _announcements;
                _newer = new TaskCompletionSource();
                newer = _newer.Task;
            }

            var fetch = games.FetchNowAsync();
            if (!fetch.IsCompleted)
            {
                // A hung fetch can last the whole call timeout: a newer change does not wait that out.
                var hung = Task.Delay(HungAfter, _time, stopped);
                await Task.WhenAny(fetch, Task.WhenAll(hung, newer)).ConfigureAwait(false);
            }

            TimeSpan delay;
            lock (_gate)
            {
                // Something newer was announced: fetch for it, without a delay.
                if (_announcements != seen)
                {
                    attempt = 0;
                    continue;
                }

                if (attempt == ChangeVersions.RetryDelays.Count || _wanted.All(w => versions.Reported(w.Key) >= w.Value))
                {
                    _wanted.Clear();
                    _following = false;
                    return;
                }

                delay = ChangeVersions.RetryDelays[attempt++];
            }

            await Task.WhenAny(Task.Delay(delay, _time, stopped), newer).ConfigureAwait(false);
            if (newer.IsCompleted)
            {
                attempt = 0;
            }
        }
    }
}
