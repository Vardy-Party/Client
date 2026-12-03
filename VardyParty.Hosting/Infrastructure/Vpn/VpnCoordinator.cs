using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;

namespace VardyParty.Hosting;

public sealed record VpnExitBinding(string Host, int Port);

public interface IVpnExitHost
{
    Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken);

    void UseToken(string token);

    Task StopAsync();
}

public sealed class LanVpnExitHost(IVpnLanAddress lan) : IVpnExitHost
{
    private VpnExitProxy? _proxy;

    public Task<VpnExitBinding> StartAsync(IVpnDialer dialer, string serviceBaseUrl, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var host = lan.Select(serviceBaseUrl);
        var address = System.Net.IPAddress.Parse(host);
        _proxy?.Stop();
        _proxy = VpnExitProxy.Start(address, 0, "", dialer);
        return Task.FromResult(new VpnExitBinding(address.ToString(), _proxy.LocalEndpoint.Port));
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
    private const int WireProxyHttpPort = 25345;
    private readonly CancellationTokenSource _watch = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _conf;
    private bool _weAreExit;
    private string? _exitHost;
    private int? _exitPort;
    private string? _tunnelToken;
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
        var stored = false;
        try
        {
            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            Enabled = false;
            await _tunnel.StartAsync(conf, WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl))
            {
                throw new InvalidOperationException("local-service was not found.");
            }

            var binding = await _exit.StartAsync(
                new WireProxyDialer(WireProxyHttpPort),
                _directory.ServiceBaseUrl,
                cancellationToken).ConfigureAwait(false);
            var storedSnapshot = await _directory.StoreAsync(conf, cancellationToken).ConfigureAwait(false);
            stored = true;
            var enabled = await _directory.EnableAsync(binding.Host, binding.Port, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(enabled.TunnelToken))
            {
                throw new InvalidOperationException("local-service did not provide a tunnel token.");
            }

            _exit.UseToken(enabled.TunnelToken);
            await StartCarrierAsync(binding.Host, binding.Port, enabled.TunnelToken, cancellationToken).ConfigureAwait(false);
            var exitReady = await _directory.MarkReadyAsync(true, enabled.TunnelToken, cancellationToken).ConfigureAwait(false);
            if (!exitReady)
            {
                throw new InvalidOperationException("VPN exit is not ready.");
            }

            _conf = conf;
            _weAreExit = true;
            _exitHost = binding.Host;
            _exitPort = binding.Port;
            _tunnelToken = enabled.TunnelToken;
            Enabled = true;
            _logger.LogInformation(
                "VPN exit is {ExitDevice} via {ServerLabel}",
                enabled.ExitDevice ?? storedSnapshot.ExitDevice,
                enabled.ServerLabel ?? storedSnapshot.ServerLabel);
            SetStatus(ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            if (stored)
            {
                try
                {
                    await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The profile was not enabled.
                }
            }

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            Enabled = false;
            SetStatus(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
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
                await StopLocalTunnelAsync().ConfigureAwait(false);
                ClearExit();
                SetEnabledState(false, "VPN is off.");
                return;
            }

            var stillOurExit = _weAreExit
                && _exitPort is not null
                && !string.IsNullOrWhiteSpace(_exitHost)
                && !string.IsNullOrWhiteSpace(_tunnelToken)
                && string.Equals(_exitHost, snapshot.ListenHost, StringComparison.Ordinal)
                && _exitPort == snapshot.ListenPort;

            if (_weAreExit && !stillOurExit)
            {
                await StopLocalTunnelAsync().ConfigureAwait(false);
                ClearExit();
            }

            if (stillOurExit)
            {
                var healthy = snapshot.ExitReady
                    && _carrier.IsConnected
                    && _carrier.Serves(_exitHost!, _exitPort!.Value, _tunnelToken!);
                if (healthy)
                {
                    SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
                    return;
                }

                await _carrier.StopAsync().ConfigureAwait(false);
                await StartCarrierAsync(_exitHost!, _exitPort!.Value, _tunnelToken!, cancellationToken).ConfigureAwait(false);
                var ready = await _directory.MarkReadyAsync(true, _tunnelToken!, cancellationToken).ConfigureAwait(false);
                if (!ready)
                {
                    SetEnabledState(false, "VPN exit is not ready.");
                    return;
                }

                SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
                return;
            }

            if (string.IsNullOrWhiteSpace(snapshot.ListenHost)
                || snapshot.ListenPort is null
                || string.IsNullOrWhiteSpace(snapshot.TunnelToken))
            {
                await _carrier.StopAsync().ConfigureAwait(false);
                SetEnabledState(false, "This device has no tunnel token.");
                return;
            }

            var sameSocket = _carrier.IsConnected
                && _carrier.Serves(snapshot.ListenHost, snapshot.ListenPort.Value, snapshot.TunnelToken);
            if (!sameSocket)
            {
                await StartCarrierAsync(
                    snapshot.ListenHost,
                    snapshot.ListenPort.Value,
                    snapshot.TunnelToken,
                    cancellationToken).ConfigureAwait(false);
            }

            SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            SetEnabledState(false, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _watch.Cancel();
        try
        {
            _tunnel.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
        }

        try
        {
            _exit.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The LAN proxy had already left.
        }

        try
        {
            _carrier.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or WebSocketException)
        {
            // The carrier socket had already left.
        }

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

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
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

    private async Task StopLocalTunnelAsync()
    {
        await StopExitAsync().ConfigureAwait(false);
        await _carrier.StopAsync().ConfigureAwait(false);
    }

    private void ClearExit()
    {
        _weAreExit = false;
        _exitHost = null;
        _exitPort = null;
        _tunnelToken = null;
    }

    private async Task StartCarrierAsync(string listenHost, int listenPort, string tunnelToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl))
        {
            throw new InvalidOperationException("local-service was not found.");
        }

        if (string.IsNullOrWhiteSpace(listenHost) || listenPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(tunnelToken))
        {
            throw new InvalidOperationException("This device has no tunnel token.");
        }

        var access = await _directory.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(access))
        {
            throw new InvalidOperationException("Not signed in.");
        }

        var uri = new UriBuilder(_directory.ServiceBaseUrl) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
        await _carrier.StartAsync(
            new VpnCarrierRequest(uri, access, _directory.ConnectionId, listenHost, listenPort, tunnelToken),
            cancellationToken).ConfigureAwait(false);
    }

    private void SetEnabledState(bool enabled, string status)
    {
        var changed = Enabled != enabled || !string.Equals(Status, status, StringComparison.Ordinal);
        Enabled = enabled;
        if (changed)
        {
            SetStatus(status);
        }
    }

    private static string ExitStatus(string? device) =>
        string.IsNullOrWhiteSpace(device) ? "VPN is on." : "VPN is on. Exit is " + device + ".";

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
