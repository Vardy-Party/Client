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
/// </summary>
public sealed class PlaybackDiagnosticsSampler : IDisposable
{
    /// <summary>The sampler the engines report to. Null until a host installs one.</summary>
    public static PlaybackDiagnosticsSampler? Shared { get; set; }

    private readonly Action<string> _log;
    private readonly TimeSpan _interval;
    private readonly Func<ProcessSnapshot> _read;
    private readonly Func<string> _work;
    private readonly Func<long> _ticks;
    private readonly int _cores;
    private readonly object _gate = new();

    private Timer? _timer;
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
        int? cores = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _interval = interval ?? TimeSpan.FromSeconds(5);
        _read = read ?? ReadProcess;
        _work = work ?? WorkActivity.Snapshot;
        _ticks = ticks ?? (() => Stopwatch.GetTimestamp());
        _cores = cores ?? Environment.ProcessorCount;
    }

    public static ProcessSnapshot ReadProcess()
    {
        using var process = Process.GetCurrentProcess();
        return new ProcessSnapshot(
            process.TotalProcessorTime,
            GC.GetTotalAllocatedBytes(),
            GC.GetTotalPauseDuration(),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            GC.GetTotalMemory(false),
            process.WorkingSet64,
            ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount);
    }

    /// <summary>Called by <see cref="DelegatingMediaEngine"/> for every engine fact.</summary>
    public void OnEngineEvent(MediaEngineEvent engineEvent)
    {
        ArgumentNullException.ThrowIfNull(engineEvent);
        switch (engineEvent.Kind)
        {
            case MediaEngineEventKind.Ready:
                Start();
                break;
            case MediaEngineEventKind.MetricsSample:
                if (engineEvent.BitrateKbps is > 0)
                {
                    _bitrateKbps = engineEvent.BitrateKbps;
                }

                if (engineEvent.IsBuffering is { } metricBuffering)
                {
                    NoteBuffering(metricBuffering);
                }

                break;
            case MediaEngineEventKind.BufferingChanged:
                if (engineEvent.IsBuffering is { } buffering)
                {
                    NoteBuffering(buffering);
                }

                break;
            case MediaEngineEventKind.Error:
                Line("error", engineEvent.Message);
                Stop();
                break;
            case MediaEngineEventKind.Ended:
            case MediaEngineEventKind.UserClose:
                Stop();
                break;
        }
    }

    /// <summary>Writes one sample line now. The timer calls this; tests call it directly.</summary>
    public void Sample()
    {
        lock (_gate)
        {
            WriteSample("sample");
        }
    }

    public void Dispose() => Stop();

    private void Start()
    {
        lock (_gate)
        {
            if (_timer is not null)
            {
                return;
            }

            _previous = _read();
            _previousTicks = _ticks();
            _expectedTick = _previousTicks + ToTicks(_interval);
            _stallsThisStream = 0;
            _buffering = false;
            _timer = new Timer(_ => Sample(), null, _interval, _interval);
            _log("[PlayDiag] start " + _work());
        }
    }

    private void Stop()
    {
        lock (_gate)
        {
            if (_timer is null)
            {
                return;
            }

            _timer.Dispose();
            _timer = null;
            _log($"[PlayDiag] stop stalls={_stallsThisStream.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private void NoteBuffering(bool buffering)
    {
        lock (_gate)
        {
            if (_timer is null || buffering == _buffering)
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
    }

    private void Line(string kind, string? detail) =>
        _log($"[PlayDiag] {kind} {detail} {_work()}".TrimEnd());

    private void WriteSample(string kind)
    {
        var now = _read();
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
