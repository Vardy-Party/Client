using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// Client#436: remembers that the tunnel program exited until a later start succeeds or the tunnel is stopped
/// on purpose. The exit event alone can arrive while a start still holds the VPN gate, when there is nothing to
/// restart yet, so the coordinator and its collaborators drive the program through this.
/// </summary>
internal sealed class TrackedVpnTunnel : IVpnTunnelProgram
{
    private readonly IVpnTunnelProgram _inner;
    private int _exits;
    private int _replaced;

    public TrackedVpnTunnel(IVpnTunnelProgram inner)
    {
        _inner = inner;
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
        var before = Exits;
        await _inner.StartAsync(conf, httpPort, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _replaced, before);
    }

    public async Task StopAsync()
    {
        var before = Exits;
        await _inner.StopAsync().ConfigureAwait(false);
        Volatile.Write(ref _replaced, before);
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
        Interlocked.Increment(ref _exits);
        ExitedUnexpectedly?.Invoke();
    }
}
