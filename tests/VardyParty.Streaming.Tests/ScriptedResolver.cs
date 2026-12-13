using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Kernel;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// A resolver script for orchestrator tests: <see cref="Yield"/> hands rows to the
/// orchestrator, and <see cref="DrainedAsync"/> completes once it has taken (and pooled)
/// every one of them. Plug <see cref="DrainedAsync"/> into
/// <c>StreamResolutionOrchestrator.PartnerLookoutAsync</c> so a fresh start picks its
/// partner from a full pool instead of racing a wall-clock lookout. One instance per test.
/// </summary>
internal sealed class ScriptedResolver
{
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once every row from <see cref="Yield"/> has been taken.</summary>
    public Task DrainedAsync(CancellationToken cancellationToken) =>
        _drained.Task.WaitAsync(cancellationToken);

    private int _asks;

    /// <summary>
    /// Like <see cref="Yield"/> for the first ask only; every later ask (the priority v2 ask, a
    /// sweep, a re-queue pass) gets no rows. Use it when the test asserts on the pool after the
    /// orchestrator removed a row: a later ask that handed the same row out again would put it
    /// straight back into the pool, at a time the test cannot control.
    /// </summary>
    public IAsyncEnumerable<EnrichedStream> YieldOnFirstAsk(params EnrichedStream[] streams) =>
        Interlocked.Increment(ref _asks) == 1 ? Yield(streams) : NoRows();

    private static async IAsyncEnumerable<EnrichedStream> NoRows()
    {
        await Task.CompletedTask;
        yield break;
    }

    public async IAsyncEnumerable<EnrichedStream> Yield(params EnrichedStream[] streams)
    {
        foreach (var stream in streams)
            yield return stream;
        // Runs when the orchestrator asks for the row after the last one: its
        // Accept/JoinPool for every row above has already run synchronously.
        _drained.TrySetResult();
        await Task.CompletedTask;
    }
}