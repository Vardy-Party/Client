using VardyParty.Catalog;
using VardyParty.Kernel;

namespace VardyParty.Hosting;

/// <summary>
/// Fetches the games when the presence socket announces a saved alias or ignored league
/// (Client#455, API#139). The message is not the only try: while <c>GET /new</c> still reports an
/// older version, or none, it is asked again after each of <see cref="ChangeVersions.RetryDelays"/>, then left to
/// the timed refresh.
/// </summary>
public sealed class CatalogChangeFollower(IEnrichedGameService games, ChangeVersions versions, TimeProvider? time = null)
    : IDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _wanted = new(StringComparer.Ordinal);
    private CancellationTokenSource? _following;

    /// <summary>Returns at once: the socket is never kept waiting for the fetch.</summary>
    public void Announced(IReadOnlyDictionary<string, long> announced)
    {
        CancellationToken token;
        lock (_gate)
        {
            var newer = false;
            foreach (var kind in ChangeVersions.CatalogKinds)
            {
                if (announced.TryGetValue(kind, out var version)
                    && version > versions.Reported(kind)
                    && (_following is null || version > _wanted.GetValueOrDefault(kind)))
                {
                    _wanted[kind] = Math.Max(version, _wanted.GetValueOrDefault(kind));
                    newer = true;
                }
            }

            if (!newer)
            {
                return;
            }

            // A newer change does not wait out the delay before the last one.
            _following?.Cancel();
            _following = new CancellationTokenSource();
            token = _following.Token;
        }

        _ = FollowAsync(token);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _following?.Cancel();
        }
    }

    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await games.FetchNowAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (attempt == ChangeVersions.RetryDelays.Count || _wanted.All(w => versions.Reported(w.Key) >= w.Value))
                    {
                        _wanted.Clear();
                        _following = null;
                        return;
                    }
                }

                await Task.Delay(ChangeVersions.RetryDelays[attempt], _time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer change took over, or the app is closing.
        }
    }
}
