using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;

namespace VardyParty.Hosting;

public sealed record VpnExitBinding(string Host, int Port);

public interface IVpnExitHost
{
    Task<VpnExitBinding> StartAsync(IVpnDialer dialer, CancellationToken cancellationToken);

    void UseToken(string token);

    Task StopAsync();
}

public sealed class LanVpnExitHost(IVpnLanAddress lan) : IVpnExitHost
{
    private VpnExitProxy? _proxy;

    public Task<VpnExitBinding> StartAsync(IVpnDialer dialer, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        _proxy?.Stop();
        _proxy = VpnExitProxy.Start(System.Net.IPAddress.Any, 0, "", dialer);
        return Task.FromResult(new VpnExitBinding(lan.Select(), _proxy.LocalEndpoint.Port));
    }

    public void UseToken(string token) => _proxy?.UseToken(token);

    public async Task StopAsync()
    {
        var proxy = _proxy;
        _proxy = null;
        if (proxy is not null)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Supplies one Mullvad profile to the local-service and keeps this device's
/// tunnel to the exit. Turning VPN on forces every client of that local-service
/// through the exit. The private key is not logged.
/// </summary>
public sealed class VpnCoordinator : IVpnCoordinator, IDisposable
{
    private readonly IVpnDirectory _directory;
    private readonly IVpnExitHost _exit;
    private readonly IVpnCarrierHost _carrier;
    private readonly IVpnTunnelProgram _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly ILogger<VpnCoordinator> _logger;
    private readonly CancellationTokenSource _watch = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _conf;
    private bool _weAreExit;
    private int _started;

    public VpnCoordinator(
        IVpnDirectory directory,
        IVpnExitHost exit,
        IVpnCarrierHost carrier,
        IVpnTunnelProgram tunnel,
        IVpnSupplyGate? supply = null,
        ILogger<VpnCoordinator>? logger = null)
    {
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = tunnel;
        _supply = supply ?? new FixedVpnSupplyGate(true);
        _logger = logger ?? NullLogger<VpnCoordinator>.Instance;
    }

    public bool Enabled { get; private set; }

    public bool CanSupply => _supply.CanSupply;

    public string Status { get; private set; } = "";

    public event Action? Changed;

    public event Action? ProfileRequested;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _ = WatchAsync(_watch.Token);
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            await DisableAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!CanSupply)
        {
            SetStatus("This device cannot supply a Mullvad profile.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            SetStatus("Choose the Mullvad configuration.");
            ProfileRequested?.Invoke();
            return;
        }

        await SupplyProfileAsync(_conf, cancellationToken).ConfigureAwait(false);
    }

    public async Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        if (!CanSupply)
        {
            SetStatus("This device cannot supply a Mullvad profile.");
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopExitAsync().ConfigureAwait(false);
            var stored = await _directory.StoreAsync(conf, cancellationToken).ConfigureAwait(false);
            await _tunnel.StartAsync(conf, 25345, cancellationToken).ConfigureAwait(false);
            var binding = await _exit.StartAsync(new WireProxyDialer(25345), cancellationToken).ConfigureAwait(false);
            var enabled = await _directory.EnableAsync(binding.Host, binding.Port, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(enabled.TunnelToken))
            {
                throw new InvalidOperationException("local-service did not provide a tunnel token.");
            }

            _exit.UseToken(enabled.TunnelToken);
            await _directory.MarkReadyAsync(true, cancellationToken).ConfigureAwait(false);
            _conf = conf;
            _weAreExit = true;
            Enabled = true;
            await StartCarrierAsync(enabled, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? stored.ExitDevice,
                enabled.ServerLabel ?? stored.ServerLabel);
            var device = enabled.ExitDevice ?? stored.ExitDevice;
            SetStatus(string.IsNullOrWhiteSpace(device) ? "VPN is on." : "VPN is on. Exit is " + device + ".");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            try
            {
                await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The profile was not enabled.
            }

            await StopExitAsync().ConfigureAwait(false);
            Enabled = false;
            _weAreExit = false;
            SetStatus(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        VpnSnapshot? snapshot;
        try
        {
            snapshot = await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            SetStatus(ex.Message);
            return;
        }

        if (snapshot is null || !snapshot.Enabled)
        {
            if (!_weAreExit)
            {
                await _carrier.StopAsync().ConfigureAwait(false);
            }

            if (!_weAreExit)
            {
                Enabled = false;
            }

            return;
        }

        Enabled = true;
        if (_weAreExit || string.IsNullOrWhiteSpace(snapshot.ListenHost) || snapshot.ListenPort is null
            || string.IsNullOrWhiteSpace(snapshot.TunnelToken))
        {
            return;
        }

        await StartCarrierAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(snapshot.ExitDevice))
        {
            SetStatus("VPN is on. Exit is " + snapshot.ExitDevice + ".");
        }
    }

    public void Dispose()
    {
        _watch.Cancel();
        _watch.Dispose();
        _gate.Dispose();
    }

    private async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await _directory.DisableAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogInformation(ex, "VPN disable did not reach the local-service");
            }

            await StopExitAsync().ConfigureAwait(false);
            await _carrier.StopAsync().ConfigureAwait(false);
            _weAreExit = false;
            Enabled = false;
            SetStatus("VPN is off.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopExitAsync()
    {
        await _tunnel.StopAsync().ConfigureAwait(false);
        await _exit.StopAsync().ConfigureAwait(false);
    }

    private async Task StartCarrierAsync(VpnSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl)
            || string.IsNullOrWhiteSpace(snapshot.ListenHost)
            || snapshot.ListenPort is null
            || string.IsNullOrWhiteSpace(snapshot.TunnelToken))
        {
            return;
        }

        var access = await _directory.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(access))
        {
            return;
        }

        var uri = new UriBuilder(_directory.ServiceBaseUrl) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
        await _carrier.StartAsync(
            new VpnCarrierRequest(uri, access, _directory.ConnectionId, snapshot.ListenHost, snapshot.ListenPort.Value, snapshot.TunnelToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
