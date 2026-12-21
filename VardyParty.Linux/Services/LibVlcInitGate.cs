namespace VardyParty.Linux.Services;

/// <summary>
/// How one wait on <see cref="LibVlcInitGate{T}"/> ended.
/// </summary>
public enum LibVlcInitStatus
{
    /// <summary>Initialisation finished; <see cref="LibVlcInitResult{T}.Value"/> is set.</summary>
    Ready,

    /// <summary>
    /// Initialisation threw (libvlc missing, bad options). Final: another wait cannot help.
    /// </summary>
    Failed,

    /// <summary>
    /// Initialisation is still running past the hard cap. It is NOT cancelled (a native call
    /// cannot be) and may still finish: a later wait then returns <see cref="Ready"/>. Until
    /// then every wait answers at once, so no caller is held up again.
    /// </summary>
    TimedOut,

    /// <summary>
    /// The caller's token fired (the viewer left, Close, dispose). The init itself keeps running
    /// and a later wait still joins it; this is not an "unavailable" verdict.
    /// </summary>
    Cancelled,
}

/// <summary>Outcome of <see cref="LibVlcInitGate{T}.WaitAsync"/>.</summary>
public sealed record LibVlcInitResult<T>(
    LibVlcInitStatus Status,
    T? Value,
    string Detail,
    string Stage,
    TimeSpan Elapsed)
    where T : class;

/// <summary>
/// Shared, single-flight libvlc bring-up. The first <see cref="WaitAsync"/> starts the work on a
/// worker thread; every later one joins the same task instead of starting another.
/// <para>
/// Why not "abandon after 15 s and disable playback for the run": on the Linux snap the first
/// <c>libvlc_new</c> has to scan every plugin (the snap ships no <c>plugins.dat</c>, see
/// <c>docs/LINUX_SUPPORT.md</c>) through a FUSE-mounted squashfs, which takes well over 15 s cold
/// under WSL. The scan finishes by itself, so cutting it off turned a slow first start into a
/// dead player for the whole run. Here a slow init is only logged (<c>onSlow</c>) and the wait
/// stays open up to a hard cap; past the cap the caller gets a clear
/// <see cref="LibVlcInitStatus.TimedOut"/> but the work keeps running and can still recover.
/// </para>
/// </summary>
public sealed class LibVlcInitGate<T> where T : class
{
    private readonly Func<Action<string>, T> _create;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private Task<T>? _task;
    private DateTime _startedUtc;
    private volatile string _stage = "not started";

    public LibVlcInitGate(
        Func<Action<string>, T> create,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTime>? utcNow = null)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Last step the create delegate reported (for the "stuck in ..." message).</summary>
    public string Stage => _stage;

    /// <summary>
    /// Completes once the init work has finished one way or the other (never faults, completes at
    /// once if it was never started). Lets a test wait for the native work deterministically instead
    /// of polling the wall clock.
    /// </summary>
    internal Task SettledAsync()
    {
        Task<T>? task;
        lock (_gate) task = _task;
        return task is null ? Task.CompletedTask : Task.WhenAny(task);
    }

    /// <summary>True once the work has been started (it may still be running).</summary>
    public bool Started
    {
        get { lock (_gate) return _task is not null; }
    }

    /// <summary>
    /// Starts the work if nobody has, then waits for it. Never throws.
    /// </summary>
    /// <param name="slowAfter">After this long still pending, <paramref name="onSlow"/> runs once.</param>
    /// <param name="hardCap">
    /// Total time since the work started that a wait may stay open. A wait that begins after the
    /// cap has already passed returns <see cref="LibVlcInitStatus.TimedOut"/> without waiting.
    /// </param>
    public async Task<LibVlcInitResult<T>> WaitAsync(
        TimeSpan slowAfter,
        TimeSpan hardCap,
        Action<string, TimeSpan>? onSlow = null,
        CancellationToken cancellationToken = default)
    {
        Task<T> task;
        DateTime started;
        lock (_gate)
        {
            if (_task is null)
            {
                _startedUtc = _utcNow();
                _task = Task.Run(() =>
                {
                    _stage = "starting";
                    return _create(step => _stage = step);
                });
            }

            task = _task;
            started = _startedUtc;
        }

        // One linked token for both timers, cancelled on the way out so none outlives the wait.
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
            if (!task.IsCompleted)
            {
                var slowRemaining = Max(TimeSpan.Zero, slowAfter - (_utcNow() - started));
                if (slowRemaining > TimeSpan.Zero)
                {
                    var slowDelay = _delay(slowRemaining, waitCts.Token);
                    if (await Task.WhenAny(task, cancelled, slowDelay).ConfigureAwait(false) == slowDelay)
                        onSlow?.Invoke(_stage, _utcNow() - started);
                }
            }

            if (!task.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                var capRemaining = Max(TimeSpan.Zero, hardCap - (_utcNow() - started));
                if (capRemaining > TimeSpan.Zero)
                    await Task.WhenAny(task, cancelled, _delay(capRemaining, waitCts.Token)).ConfigureAwait(false);
            }
        }
        finally
        {
            waitCts.Cancel();
        }

        var elapsed = _utcNow() - started;
        if (!task.IsCompleted && cancellationToken.IsCancellationRequested)
        {
            return new LibVlcInitResult<T>(LibVlcInitStatus.Cancelled, null, "cancelled", _stage, elapsed);
        }

        if (!task.IsCompleted)
        {
            return new LibVlcInitResult<T>(
                LibVlcInitStatus.TimedOut, null,
                $"libvlc did not finish starting within {hardCap.TotalSeconds:0}s",
                _stage, elapsed);
        }

        if (task.IsFaulted)
        {
            var error = task.Exception!.GetBaseException();
            return new LibVlcInitResult<T>(
                LibVlcInitStatus.Failed, null, error.Message, _stage, elapsed);
        }

        return new LibVlcInitResult<T>(LibVlcInitStatus.Ready, task.Result, string.Empty, _stage, elapsed);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

/// <summary>
/// Owns the current <see cref="LibVlcInitGate{T}"/> and replaces it when the value it produced is
/// dead (a libvlc pair that was abandoned as wedged), so the next wait starts a fresh init instead
/// of handing the dead one back ("the next play builds a fresh one").
/// <para>
/// The decision cannot be read from the service's "current session": abandoning clears that, which
/// is how the first version of this fix never replaced anything (review cycle 1, P0).
/// </para>
/// </summary>
public sealed class LibVlcInitSlot<T> where T : class
{
    private readonly Func<LibVlcInitGate<T>> _newGate;
    private readonly Func<T, bool> _isDead;
    private readonly object _lock = new();
    private LibVlcInitGate<T>? _gate;

    public LibVlcInitSlot(Func<LibVlcInitGate<T>> newGate, Func<T, bool> isDead)
    {
        _newGate = newGate ?? throw new ArgumentNullException(nameof(newGate));
        _isDead = isDead ?? throw new ArgumentNullException(nameof(isDead));
    }

    /// <summary>How many gates (inits) have been created so far.</summary>
    public int GatesCreated { get; private set; }

    public async Task<LibVlcInitResult<T>> WaitAsync(
        TimeSpan slowAfter,
        TimeSpan hardCap,
        Action<string, TimeSpan>? onSlow = null,
        CancellationToken cancellationToken = default)
    {
        var gate = Current(replace: null);
        var result = await gate.WaitAsync(slowAfter, hardCap, onSlow, cancellationToken).ConfigureAwait(false);
        if (result.Status == LibVlcInitStatus.Ready && _isDead(result.Value!))
        {
            // Only the caller that still sees the dead gate replaces it; a concurrent caller that
            // already swapped it in is joined, so two dead-session callers start one init, not two.
            gate = Current(replace: gate);
            result = await gate.WaitAsync(slowAfter, hardCap, onSlow, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Completes once the current gate's native work has finished (see <see cref="LibVlcInitGate{T}.SettledAsync"/>).</summary>
    internal Task SettledAsync()
    {
        LibVlcInitGate<T>? gate;
        lock (_lock) gate = _gate;
        return gate?.SettledAsync() ?? Task.CompletedTask;
    }

    private LibVlcInitGate<T> Current(LibVlcInitGate<T>? replace)
    {
        lock (_lock)
        {
            if (_gate is null || (replace is not null && ReferenceEquals(_gate, replace)))
            {
                _gate = _newGate();
                GatesCreated++;
            }

            return _gate;
        }
    }
}

/// <summary>
/// Cancelling a source that another thread may already have disposed (Close racing the end of a
/// play) must be a no-op, never an exception on the UI thread.
/// </summary>
public static class CancellationSourceSafeCancel
{
    /// <summary>Cancels <paramref name="source"/>; null or already disposed is fine. True if it threw nothing.</summary>
    public static bool TryCancelSafe(this CancellationTokenSource? source)
    {
        if (source is null)
            return true;

        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }
}
