using VardyParty.Hosting;
using VardyParty.Ports;

namespace VardyParty.ProtocolAgent;

/// <summary>
/// Stands in for the WireGuard tunnel program. Start brings up the <see cref="MockExit"/>
/// on the port the coordinator chose, then reports WireGuard stats: bytes sent at once
/// (handshake initiated) and a handshake time after <see cref="HandshakeDelay"/> (handshake
/// complete), unless <see cref="NeverHandshake"/>. <see cref="Crash"/> ends the "process".
/// </summary>
public sealed class FakeTunnelProgram(MockExit exit) : IVpnTunnelProgram
{
    private DateTimeOffset _startedAt;
    private volatile bool _running;

    public TimeSpan HandshakeDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    public bool NeverHandshake { get; set; }

    public bool RefuseStart { get; set; }

    public int Starts { get; private set; }

    public int Stops { get; private set; }

    public bool IsRunning => _running;

    public string? LastConf { get; private set; }

    public int HttpPort { get; private set; }

    public event Action? ExitedUnexpectedly;

    public event Action<VpnPhase>? StageReached;

    public Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken)
    {
        if (RefuseStart)
        {
            throw new InvalidOperationException("tunnel program refused to start (mock)");
        }

        if (string.IsNullOrWhiteSpace(conf) || !conf.Contains("[Interface]", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("not a WireGuard profile");
        }

        LastConf = conf;
        exit.Start(httpPort);
        HttpPort = exit.Port;
        _startedAt = DateTimeOffset.UtcNow;
        _running = true;
        Starts++;
        StageReached?.Invoke(VpnPhase.BringingTunnelUp);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        if (_running)
        {
            Stops++;
        }

        _running = false;
        exit.Stop();
        return Task.CompletedTask;
    }

    public Task<WireGuardTunnelStats?> ReadStatsAsync(CancellationToken cancellationToken)
    {
        if (!_running)
        {
            return Task.FromResult<WireGuardTunnelStats?>(null);
        }

        var handshook = !NeverHandshake && DateTimeOffset.UtcNow - _startedAt >= HandshakeDelay;
        return Task.FromResult<WireGuardTunnelStats?>(new WireGuardTunnelStats(
            handshook ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : 0,
            TxBytes: 148,
            RxBytes: handshook ? 92 : 0));
    }

    /// <summary>The tunnel process dies under the coordinator (not via StopAsync).</summary>
    public void Crash()
    {
        _running = false;
        exit.Stop();
        ExitedUnexpectedly?.Invoke();
    }

    public void Dispose() => exit.Stop();
}
