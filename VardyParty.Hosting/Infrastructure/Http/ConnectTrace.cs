using System.Diagnostics;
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
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly List<string> _finished = [];
    private readonly object _gate = new();
    private readonly Timer _slow;
    private string _stage = "start";
    private long _stageStarted = Stopwatch.GetTimestamp();
    private bool _reportedSlow;
    private bool _done;

    public ConnectTrace(ILogger logger, string host, int port, TimeSpan slowAfter)
    {
        _logger = logger;
        _host = host;
        _port = port;
        _slow = new Timer(_ => ReportSlow(), null, slowAfter, Timeout.InfiniteTimeSpan);
    }

    public void Enter(string stage)
    {
        lock (_gate)
        {
            if (_stage != "start")
                _finished.Add(_stage + "=" + Elapsed(_stageStarted) + "ms");
            _stage = stage;
            _stageStarted = Stopwatch.GetTimestamp();
        }
    }

    public void Attempt(IPAddress address) => Enter("tcp:" + address);

    public void Succeeded() => Finish(null);

    public void Failed(Exception error) => Finish(error.GetType().Name);

    // A TLS handshake that fails has no callback, so this says "not connected", not "still waiting".
    private void ReportSlow()
    {
        lock (_gate)
        {
            if (_done)
                return;
            _reportedSlow = true;
            _logger.LogWarning(
                "[connect-trace] {Host}:{Port} not connected after {Total} ms, last stage {Stage} ({Done})",
                _host, _port, Elapsed(_started), _stage, string.Join(' ', _finished));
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

            _finished.Add(_stage + "=" + Elapsed(_stageStarted) + "ms");
            _logger.LogWarning(
                "[connect-trace] {Host}:{Port} {Outcome} after {Total} ms ({Done})",
                _host, _port, error ?? "connected", Elapsed(_started), string.Join(' ', _finished));
        }
    }

    private static long Elapsed(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;
}
