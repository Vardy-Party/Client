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
    private int _abandoning;
    private CancellationTokenSource _abandon = new();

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
        CancellationToken abandoned;
        lock (_gate)
        {
            _stopped = false;
            before = _exits;
            abandoned = _abandon.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abandoned);
        try
        {
            abandoned.ThrowIfCancellationRequested();
            try
            {
                await _inner.StartAsync(conf, httpPort, linked.Token).ConfigureAwait(false);
            }
            catch (TunnelNotReadyException) when (!linked.IsCancellationRequested && !IsStopped)
            {
                _logger.LogInformation("The WireGuard tunnel program was not ready in time; starting it once more");
                await _inner.StartAsync(conf, httpPort, linked.Token).ConfigureAwait(false);
            }

            abandoned.ThrowIfCancellationRequested();
        }
        catch (Exception) when (abandoned.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TunnelStartAbandonedException();
        }

        Volatile.Write(ref _replaced, before);
    }

    /// <summary>
    /// Client#559: gives up a start in progress, and every start asked for until the result is disposed, with
    /// <see cref="TunnelStartAbandonedException"/>. So that whoever turns the VPN off is not kept waiting.
    /// </summary>
    public IDisposable AbandonStarts()
    {
        CancellationTokenSource abandon;
        lock (_gate)
        {
            _abandoning++;
            abandon = _abandon;
        }

        // Outside the lock: cancelling runs the start's continuations.
        abandon.Cancel();
        return new Abandonment(this);
    }

    private void EndAbandonment()
    {
        lock (_gate)
        {
            if (--_abandoning == 0)
            {
                _abandon = new CancellationTokenSource();
            }
        }
    }

    private sealed class Abandonment(TrackedVpnTunnel owner) : IDisposable
    {
        private TrackedVpnTunnel? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndAbandonment();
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
