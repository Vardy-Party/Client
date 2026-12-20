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
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private Task<T>? _task;
    private DateTime _startedUtc;
    private volatile string _stage = "not started";

    public LibVlcInitGate(
        Func<Action<string>, T> create,
        Func<TimeSpan, Task>? delay = null,
        Func<DateTime>? utcNow = null)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Last step the create delegate reported (for the "stuck in ..." message).</summary>
    public string Stage => _stage;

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
        Action<string, TimeSpan>? onSlow = null)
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

        if (!task.IsCompleted)
        {
            var slowRemaining = Max(TimeSpan.Zero, slowAfter - (_utcNow() - started));
            if (slowRemaining > TimeSpan.Zero
                && await Task.WhenAny(task, _delay(slowRemaining)).ConfigureAwait(false) != task)
            {
                onSlow?.Invoke(_stage, _utcNow() - started);
            }
        }

        if (!task.IsCompleted)
        {
            var capRemaining = Max(TimeSpan.Zero, hardCap - (_utcNow() - started));
            if (capRemaining > TimeSpan.Zero)
                await Task.WhenAny(task, _delay(capRemaining)).ConfigureAwait(false);
        }

        var elapsed = _utcNow() - started;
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
