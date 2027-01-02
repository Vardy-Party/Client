using System.Net;
using Microsoft.Extensions.Logging;

namespace VardyParty.Hosting;

/// <summary>
/// Says which stage of opening a connection is taking the time (Client#217): DNS, TCP, the VPN
/// tunnel or TLS. It logs only when a connection is slow or fails, and only the host, port and
/// node address. It changes nothing about how the connection is made.
/// </summary>
internal sealed class ConnectTrace
{
    private readonly ILogger _logger;
    private readonly string _host;
    private readonly int _port;
    private readonly TimeProvider _time;
    private readonly long _started;
    private readonly List<string> _finished = [];
    // Addresses race each other (IPv6 and IPv4), so each attempt is timed on its own.
    private readonly Dictionary<IPAddress, long> _attempts = [];
    private readonly object _gate = new();
    private readonly ITimer _slow;
    private string _stage = "start";
    private long _stageStarted;
    private bool _reportedSlow;
    private bool _done;

    public ConnectTrace(ILogger logger, string host, int port, TimeSpan slowAfter, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _started = _stageStarted = _time.GetTimestamp();
        _logger = logger;
        _host = host;
        _port = port;
        _slow = _time.CreateTimer(_ => ReportSlow(), null, slowAfter, Timeout.InfiniteTimeSpan);
    }

    public void Enter(string stage)
    {
        lock (_gate)
        {
            CloseStage();
            _stage = stage;
            _stageStarted = _time.GetTimestamp();
        }
    }

    public void Attempt(IPAddress address)
    {
        lock (_gate)
        {
            if (_stage != "tcp")
            {
                CloseStage();
                _stage = "tcp";
                _stageStarted = _time.GetTimestamp();
            }

            _attempts[address] = _time.GetTimestamp();
        }
    }

    public void AttemptEnded(IPAddress address, Exception? error)
    {
        lock (_gate)
        {
            if (!_done && _attempts.Remove(address, out var started))
                _finished.Add("tcp:" + address + "=" + Elapsed(started) + "ms(" + (error?.GetType().Name ?? "connected") + ")");
        }
    }

    public void Succeeded() => Finish(null);

    public void Failed(Exception error) => Finish(error.GetType().Name);

    /// <summary>The connection was closed before it was ready to use: a TLS handshake that failed.</summary>
    public void Abandoned()
    {
        lock (_gate)
        {
            if (_stage == "tls")
                Finish("tls failed");
        }
    }

    private void ReportSlow()
    {
        lock (_gate)
        {
            if (_done)
                return;
            _reportedSlow = true;
            _logger.LogWarning(
                "[connect-trace] {Host}:{Port} not connected after {Total} ms, last stage {Stage} ({Done})",
                _host, _port, Elapsed(_started), _stage, Stages());
        }
    }

    private void Finish(string? error)
    {
        lock (_gate)
        {
            if (_done)
                return;
            _done = true;
            _slow.Dispose();
            if (!_reportedSlow && error is null)
                return;

            var stages = Stages();
            _logger.LogWarning(
                "[connect-trace] {Host}:{Port} {Outcome} after {Total} ms ({Done})",
                _host, _port, error ?? "connected", Elapsed(_started), stages);
        }
    }

    // Called with _gate held. The tcp stage is told by its attempts.
    private void CloseStage()
    {
        if (_stage is not ("start" or "tcp"))
            _finished.Add(_stage + "=" + Elapsed(_stageStarted) + "ms");
    }

    // Called with _gate held: what has ended, then what is still going on.
    private string Stages()
    {
        var all = new List<string>(_finished);
        all.AddRange(_attempts.Select(a => "tcp:" + a.Key + "=" + Elapsed(a.Value) + "ms(pending)"));
        if (_stage is not ("start" or "tcp"))
            all.Add(_stage + "=" + Elapsed(_stageStarted) + "ms");
        return string.Join(' ', all);
    }

    private long Elapsed(long since) => (long)_time.GetElapsedTime(since).TotalMilliseconds;
}
