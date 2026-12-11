using System.Diagnostics;
using System.Globalization;
using VardyParty.Kernel;

namespace VardyParty.Playback;

/// <summary>What this process was using at one instant. Cumulative counters, so two reads make a rate.</summary>
public readonly record struct ProcessSnapshot(
    TimeSpan CpuTime,
    long AllocatedBytes,
    TimeSpan GcPause,
    int Gen0,
    int Gen1,
    int Gen2,
    long HeapBytes,
    long WorkingSetBytes,
    int ThreadPoolThreads,
    long ThreadPoolPending);

/// <summary>
/// Measures the device while a stream plays and writes one line every few seconds, plus a
/// line at the start and end of each stall. It answers "what was the device doing when the
/// picture stuttered": CPU, allocation and GC pauses, thread-pool backlog, how late its own
/// timer fired (a starved pool or a stuck process fires late), and which background work
/// (<see cref="WorkActivity"/>) was running. It measures only; it never changes playback.
/// <para>
/// One measured stream is one attach generation. A <see cref="MediaEngineEventKind.Ready"/>
/// for a new generation closes the previous stream's session (with a <c>stop</c> line) and
/// starts a clean one, so stall counts, buffering state and bitrate never carry across a
/// switch. Facts from a generation that is no longer current are ignored.
/// </para>
/// <para>
/// <c>isEnabled</c> is asked each time a stream starts. When it says no, nothing is measured
/// or written for that stream.
/// </para>
/// </summary>
public sealed class PlaybackDiagnosticsSampler : IMediaEngineObserver, IDisposable
{
    private readonly Action<string> _log;
    private readonly TimeSpan _interval;
    private readonly Func<ProcessSnapshot>? _read;
    private readonly Func<string> _work;
    private readonly Func<long> _ticks;
    private readonly int _cores;
    private readonly Func<bool> _isEnabled;
    private readonly object _gate = new();

    private Process? _process;
    private Timer? _timer;
    private long _generation;
    private ProcessSnapshot _previous;
    private long _previousTicks;
    private long _expectedTick;
    private int? _bitrateKbps;
    private bool _buffering;
    private long _stallStartTicks;
    private int _stallsThisStream;

    public PlaybackDiagnosticsSampler(
        Action<string> log,
        TimeSpan? interval = null,
        Func<ProcessSnapshot>? read = null,
        Func<string>? work = null,
        Func<long>? ticks = null,
        int? cores = null,
        Func<bool>? isEnabled = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _interval = interval ?? TimeSpan.FromSeconds(5);
        _read = read;
        _work = work ?? WorkActivity.Snapshot;
        _ticks = ticks ?? (() => Stopwatch.GetTimestamp());
        _cores = cores ?? Environment.ProcessorCount;
        _isEnabled = isEnabled ?? (() => true);
    }

    /// <summary>Called by <see cref="DelegatingMediaEngine"/> for every engine fact.</summary>
    public void OnEngineEvent(MediaEngineEvent engineEvent)
    {
        ArgumentNullException.ThrowIfNull(engineEvent);
        switch (engineEvent.Kind)
        {
            case MediaEngineEventKind.Ready:
                Start(engineEvent.Generation);
                break;
            case MediaEngineEventKind.MetricsSample:
                NoteMetrics(engineEvent);
                break;
            case MediaEngineEventKind.BufferingChanged:
                if (engineEvent.IsBuffering is { } buffering)
                {
                    NoteBuffering(engineEvent.Generation, buffering);
                }

                break;
            case MediaEngineEventKind.Error:
                NoteError(engineEvent);
                break;
            case MediaEngineEventKind.Ended:
                Stop(engineEvent.Generation);
                break;
            case MediaEngineEventKind.UserClose:
                // The user left; there is no generation on a user fact.
                Stop(generation: null);
                break;
        }
    }

    /// <summary>
    /// Writes one sample line now. The timer calls this; tests call it directly. Writes
    /// nothing outside a running session, so a tick that was already in flight when the
    /// session stopped cannot add a line after <c>stop</c>.
    /// </summary>
    public void Sample()
    {
        lock (_gate)
        {
            if (_timer is null)
            {
                return;
            }

            WriteSample("sample");
        }
    }

    public void Dispose()
    {
        Stop(generation: null);
        lock (_gate)
        {
            _process?.Dispose();
            _process = null;
        }
    }

    private void Start(long generation)
    {
        lock (_gate)
        {
            if (_timer is not null)
            {
                if (_generation == generation)
                {
                    // Same stream announced twice: already measuring it.
                    return;
                }

                // A new stream without an Ended/UserClose for the old one (a switch or re-attach).
                StopLocked();
            }

            if (!_isEnabled())
            {
                // Off: no timer, no process reads, no lines. Every later fact finds no session.
                return;
            }

            _generation = generation;
            _previous = Read();
            _previousTicks = _ticks();
            _expectedTick = _previousTicks + ToTicks(_interval);
            _stallsThisStream = 0;
            _buffering = false;
            _bitrateKbps = null;
            _timer = new Timer(_ => Sample(), null, _interval, _interval);
            _log("[PlayDiag] start " + _work());
        }
    }

    private void Stop(long? generation)
    {
        lock (_gate)
        {
            if (generation is { } stale && stale != _generation)
            {
                return;
            }

            StopLocked();
        }
    }

    private void StopLocked()
    {
        if (_timer is null)
        {
            return;
        }

        _timer.Dispose();
        _timer = null;
        _log($"[PlayDiag] stop stalls={_stallsThisStream.ToString(CultureInfo.InvariantCulture)}");
    }

    private void NoteMetrics(MediaEngineEvent engineEvent)
    {
        lock (_gate)
        {
            if (_timer is null || engineEvent.Generation != _generation)
            {
                return;
            }

            if (engineEvent.BitrateKbps is > 0)
            {
                _bitrateKbps = engineEvent.BitrateKbps;
            }

            if (engineEvent.IsBuffering is { } buffering)
            {
                NoteBufferingLocked(buffering);
            }
        }
    }

    private void NoteBuffering(long generation, bool buffering)
    {
        lock (_gate)
        {
            if (_timer is null || generation != _generation)
            {
                return;
            }

            NoteBufferingLocked(buffering);
        }
    }

    private void NoteBufferingLocked(bool buffering)
    {
        if (buffering == _buffering)
        {
            return;
        }

        _buffering = buffering;
        if (buffering)
        {
            _stallsThisStream++;
            _stallStartTicks = _ticks();
            WriteSample("stall-start");
        }
        else
        {
            var heldMs = (long)((_ticks() - _stallStartTicks) * 1000.0 / Stopwatch.Frequency);
            WriteSample("stall-end held=" + heldMs.ToString(CultureInfo.InvariantCulture) + "ms");
        }
    }

    private void NoteError(MediaEngineEvent engineEvent)
    {
        lock (_gate)
        {
            // An error from a stream that is no longer the measured one says nothing about this one.
            if (_timer is not null && engineEvent.Generation != _generation)
            {
                return;
            }

            // Engine text can quote the playlist or segment URL, which carries the stream token.
            _log($"[PlayDiag] error {LogRedaction.RedactUrls(engineEvent.Message)} {_work()}".TrimEnd());
            StopLocked();
        }
    }

    private ProcessSnapshot Read()
    {
        if (_read is not null)
        {
            return _read();
        }

        // One Process object for the session: building a new one every tick costs the very
        // CPU and allocation this log is trying to measure.
        _process ??= Process.GetCurrentProcess();
        _process.Refresh();
        return new ProcessSnapshot(
            _process.TotalProcessorTime,
            GC.GetTotalAllocatedBytes(),
            GC.GetTotalPauseDuration(),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            GC.GetTotalMemory(false),
            _process.WorkingSet64,
            ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount);
    }

    private void WriteSample(string kind)
    {
        var now = Read();
        var nowTicks = _ticks();
        var elapsed = Math.Max(0.001, (nowTicks - _previousTicks) / (double)Stopwatch.Frequency);
        var cpuPct = (now.CpuTime - _previous.CpuTime).TotalSeconds / elapsed * 100.0;
        var allocMbPerSec = (now.AllocatedBytes - _previous.AllocatedBytes) / 1048576.0 / elapsed;
        var gcPauseMs = (now.GcPause - _previous.GcPause).TotalMilliseconds;
        // How late this tick ran against its schedule. Stall-start/end lines fall between ticks, so skip them.
        var lateMs = kind == "sample"
            ? Math.Max(0, (nowTicks - _expectedTick) * 1000.0 / Stopwatch.Frequency)
            : 0;

        var inv = CultureInfo.InvariantCulture;
        _log(string.Create(inv,
            $"[PlayDiag] {kind} cpu={cpuPct:0}%/{_cores * 100}% alloc={allocMbPerSec:0.0}MB/s " +
            $"gc={now.Gen0 - _previous.Gen0}/{now.Gen1 - _previous.Gen1}/{now.Gen2 - _previous.Gen2} " +
            $"gcpause={gcPauseMs:0}ms heap={now.HeapBytes / 1048576}MB ws={now.WorkingSetBytes / 1048576}MB " +
            $"tp={now.ThreadPoolThreads} tpq={now.ThreadPoolPending} late={lateMs:0}ms " +
            $"bitrate={(_bitrateKbps is { } kbps ? kbps.ToString(inv) : "n/a")}kbps work={_work()}"));

        if (kind == "sample")
        {
            _previous = now;
            _previousTicks = nowTicks;
            _expectedTick = nowTicks + ToTicks(_interval);
        }
    }

    private static long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
}
