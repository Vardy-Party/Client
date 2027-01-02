using VardyParty.Ports;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace VardyParty.Hosting;

/// <summary>
/// Client#436: remembers that the tunnel program exited until a later start succeeds or the tunnel is stopped
/// on purpose. The exit event alone can arrive while a start still holds the VPN gate, when there is nothing to
/// restart yet, so the coordinator and its collaborators drive the program through this.
/// Client#457: a program that is slow to become ready is started once more, at once.
/// </summary>
internal sealed class TrackedVpnTunnel : IVpnTunnelProgram
{
    private readonly IVpnTunnelProgram _inner;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private int _exits;
    private int _replaced;
    private bool _stopped;

    public TrackedVpnTunnel(IVpnTunnelProgram inner, ILogger? logger = null)
    {
        _inner = inner;
        _logger = logger ?? NullLogger.Instance;
        _inner.ExitedUnexpectedly += OnExited;
    }

    public event Action? ExitedUnexpectedly;

    public event Action<VpnPhase>? StageReached
    {
        add => _inner.StageReached += value;
        remove => _inner.StageReached -= value;
    }

    /// <summary>Unexpected exits seen so far.</summary>
    public int Exits => Volatile.Read(ref _exits);

    /// <summary>The program exited and nothing has started or stopped it since.</summary>
    public bool HasExited => Exits != Volatile.Read(ref _replaced);

    public int HttpPort => _inner.HttpPort;

    public async Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken)
    {
        // Counted before the start: an exit during it belongs to the new run. A failed start replaces nothing.
        int before;
        lock (_gate)
        {
            _stopped = false;
            before = _exits;
        }

        try
        {
            await _inner.StartAsync(conf, httpPort, cancellationToken).ConfigureAwait(false);
        }
        catch (TunnelNotReadyException) when (!cancellationToken.IsCancellationRequested && !IsStopped)
        {
            _logger.LogInformation("The WireGuard tunnel program was not ready in time; starting it once more");
            var again = _inner is IVpnTunnelRetry retry
                ? retry.RetryStartAsync(conf, httpPort, cancellationToken)
                : _inner.StartAsync(conf, httpPort, cancellationToken);
            await again.ConfigureAwait(false);
        }

        Volatile.Write(ref _replaced, before);
    }

    private bool IsStopped
    {
        get
        {
            lock (_gate)
            {
                return _stopped;
            }
        }
    }

    public Task StopAsync()
    {
        // The program raises its exit outside its own lock, so one can still arrive after this stop.
        lock (_gate)
        {
            _stopped = true;
            Volatile.Write(ref _replaced, _exits);
        }

        return _inner.StopAsync();
    }

    public Task<WireGuardTunnelStats?> ReadStatsAsync(CancellationToken cancellationToken) =>
        _inner.ReadStatsAsync(cancellationToken);

    public void Dispose()
    {
        _inner.ExitedUnexpectedly -= OnExited;
        _inner.Dispose();
    }

    private void OnExited()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            Interlocked.Increment(ref _exits);
        }

        ExitedUnexpectedly?.Invoke();
    }
}
