using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace VardyParty.Kernel;

/// <summary>
/// Process-wide count of background work in flight, by name ("resolve-fb", "health", "relay").
/// Playback diagnostics read it to say what else the device was doing when a stream stalled.
/// Counting only: it never decides anything.
/// </summary>
public static class WorkActivity
{
    private sealed class Counter
    {
        public int Active;
    }

    private static readonly ConcurrentDictionary<string, Counter> Counters = new(StringComparer.Ordinal);

    /// <summary>Marks one unit of <paramref name="name"/> work as running until the result is disposed.</summary>
    public static IDisposable Begin(string name)
    {
        var counter = Counters.GetOrAdd(name, static _ => new Counter());
        Interlocked.Increment(ref counter.Active);
        return new Scope(counter);
    }

    /// <summary>
    /// Runs <paramref name="start"/> and counts it as <paramref name="name"/> work until the
    /// task it returns finishes. The count is released when <paramref name="start"/> throws
    /// before returning a task, and when the task faults or is cancelled, so a failure can
    /// never leave the count above zero. <paramref name="start"/> runs synchronously, like a
    /// direct call, up to its first await.
    /// </summary>
    public static async Task<T> TrackAsync<T>(string name, Func<Task<T>> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        using var work = Begin(name);
        return await start().ConfigureAwait(false);
    }

    /// <summary>Current active counts, for example <c>health=1 relay=12 resolve-fb=3</c>; names at zero are left out.</summary>
    public static string Snapshot()
    {
        var builder = new StringBuilder();
        foreach (var (name, counter) in Counters.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var active = Volatile.Read(ref counter.Active);
            if (active <= 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(name).Append('=').Append(active.ToString(CultureInfo.InvariantCulture));
        }

        return builder.Length == 0 ? "idle" : builder.ToString();
    }

    private sealed class Scope(Counter counter) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref counter.Active);
            }
        }
    }
}
