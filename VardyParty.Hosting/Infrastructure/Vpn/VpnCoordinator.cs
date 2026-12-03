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
/// Runs the in-app Mullvad WireGuard tunnel for this device's own internet
/// connections (API, playlists, video segments) and, when a local-service is
/// reachable on the LAN, supplies the profile and acts as the LAN exit so
/// local-service scrapes and non-exit LAN devices (such as Android TV) share
/// the exact same Mullvad exit IP. The private key is never logged.
/// </summary>
public sealed class VpnCoordinator : IVpnCoordinator, IDisposable
{
    private readonly IVpnDirectory _directory;
    private readonly IVpnExitHost _exit;
    private readonly IVpnCarrierHost _carrier;
    private readonly IVpnTunnelProgram _tunnel;
    private readonly IVpnSupplyGate _supply;
    private readonly VpnClientTransport? _transport;
    private readonly IVpnProfileStore _profileStore;
    private readonly ILogger<VpnCoordinator> _logger;
    private const int WireProxyHttpPort = 25345;
    private readonly CancellationTokenSource _watch = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _conf;
    private bool _weAreExit;
    private bool _attachedToLocalService;
    private int _activeLocalTunnelPort;
    private string? _exitHost;
    private int? _exitPort;
    private string? _tunnelToken;
    private string? _remoteExitHost;
    private int? _remoteExitPort;
    private string? _remoteTunnelToken;
    private string? _lastError;
    private int _started;

    public VpnCoordinator(
        IVpnDirectory directory,
        IVpnExitHost exit,
        IVpnCarrierHost carrier,
        IVpnTunnelProgram tunnel,
        IVpnSupplyGate? supply = null,
        ILogger<VpnCoordinator>? logger = null,
        VpnClientTransport? transport = null,
        IVpnProfileStore? profileStore = null)
    {
        _directory = directory;
        _exit = exit;
        _carrier = carrier;
        _tunnel = tunnel;
        _supply = supply ?? new FixedVpnSupplyGate(true);
        _transport = transport;
        _profileStore = profileStore ?? new InMemoryVpnProfileStore();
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
            SetStatus("This device cannot supply a WireGuard profile.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            _conf = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(_conf))
        {
            SetStatus("Choose a WireGuard profile.");
            ProfileRequested?.Invoke();
            return;
        }

        await SupplyProfileAsync(_conf, cancellationToken).ConfigureAwait(false);
    }

    public async Task SupplyProfileAsync(string conf, CancellationToken cancellationToken = default)
    {
        if (!CanSupply)
        {
            SetStatus("This device cannot supply a WireGuard profile.");
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stored = false;
        try
        {
            _lastError = null;
            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            Enabled = false;

            await _tunnel.StartAsync(conf, WireProxyHttpPort, cancellationToken).ConfigureAwait(false);
            var boundPort = _tunnel.HttpPort > 0 ? _tunnel.HttpPort : WireProxyHttpPort;
            _activeLocalTunnelPort = boundPort;
            _conf = conf;
            await _profileStore.SaveAsync(conf, cancellationToken).ConfigureAwait(false);

            // Route this device's own internet traffic through the local Mullvad tunnel immediately.
            _transport?.Use(new WireProxyDialer(boundPort));

            var hasLocalService = await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false);
            if (!hasLocalService)
            {
                _weAreExit = true;
                _attachedToLocalService = false;
                Enabled = true;
                _logger.LogInformation("VPN is on in standalone mode on this device (no local-service found)");
                SetStatus("VPN is on (this device).");
                return;
            }

            var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(conf, boundPort, cancellationToken)
                .ConfigureAwait(false);
            stored = true;

            _weAreExit = true;
            _attachedToLocalService = true;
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
            ClearRemoteTransport();
            Enabled = false;
            _lastError = ex.Message;
            _logger.LogWarning(ex, "WireGuard VPN startup failed");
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
            // Standalone mode (this device is running local wireproxy without local-service):
            // keep local VPN active, and attach to local-service if it appears on the LAN.
            if (_weAreExit && !_attachedToLocalService)
            {
                if (!string.IsNullOrWhiteSpace(_conf)
                    && _activeLocalTunnelPort > 0
                    && await TryProbeLocalServiceAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        var (binding, storedSnapshot, enabled) = await AttachExitToLocalServiceAsync(
                            _conf,
                            _activeLocalTunnelPort,
                            cancellationToken).ConfigureAwait(false);
                        _attachedToLocalService = true;
                        _exitHost = binding.Host;
                        _exitPort = binding.Port;
                        _tunnelToken = enabled.TunnelToken;
                        SetEnabledState(true, ExitStatus(enabled.ExitDevice ?? storedSnapshot.ExitDevice));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
                    {
                        // Keep standalone client VPN running even if local-service attach fails transiently.
                        _logger.LogDebug(ex, "Deferred attach to local-service did not succeed; staying in standalone VPN mode");
                    }
                }

                return;
            }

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
                ClearRemoteTransport();
                SetEnabledState(false, _lastError ?? "VPN is off.");
                return;
            }

            _lastError = null;

            var stillOurExit = _weAreExit
                && _attachedToLocalService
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
                ClearRemoteTransport();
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

            UseRemoteTransportIfChanged(snapshot.ListenHost, snapshot.ListenPort.Value, snapshot.TunnelToken);
            SetEnabledState(true, ExitStatus(snapshot.ExitDevice));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or WebSocketException)
        {
            ClearRemoteTransport();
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
        _transport?.Clear();
        try
        {
            _tunnel.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The tunnel process had already left.
        }

        if (_tunnel is IDisposable disposableTunnel)
        {
            try
            {
                disposableTunnel.Dispose();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // The tunnel process had already left.
            }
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

    private async Task<bool> TryProbeLocalServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _directory.GetAsync(cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(_directory.ServiceBaseUrl);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            return false;
        }
    }

    private async Task<(VpnExitBinding Binding, VpnSnapshot Stored, VpnSnapshot Enabled)> AttachExitToLocalServiceAsync(
        string conf,
        int boundPort,
        CancellationToken cancellationToken)
    {
        var binding = await _exit.StartAsync(
            new WireProxyDialer(boundPort),
            _directory.ServiceBaseUrl!,
            cancellationToken).ConfigureAwait(false);
        var storedSnapshot = await _directory.StoreAsync(conf, cancellationToken).ConfigureAwait(false);
        VpnSnapshot enabled;
        try
        {
            enabled = await _directory.EnableAsync(binding.Host, binding.Port, cancellationToken).ConfigureAwait(false);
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
        }
        catch
        {
            try
            {
                await _directory.DisableAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The profile was not enabled.
            }

            throw;
        }

        return (binding, storedSnapshot, enabled);
    }

    private async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_attachedToLocalService || !_weAreExit)
            {
                try
                {
                    await _directory.DisableAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogInformation(ex, "VPN disable did not reach the local-service");
                }
            }

            await StopLocalTunnelAsync().ConfigureAwait(false);
            ClearExit();
            ClearRemoteTransport();
            _lastError = null;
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
        _transport?.Clear();
        await StopExitAsync().ConfigureAwait(false);
        await _carrier.StopAsync().ConfigureAwait(false);
    }

    private void ClearExit()
    {
        _weAreExit = false;
        _attachedToLocalService = false;
        _activeLocalTunnelPort = 0;
        _exitHost = null;
        _exitPort = null;
        _tunnelToken = null;
    }

    private void UseRemoteTransportIfChanged(string listenHost, int listenPort, string tunnelToken)
    {
        if (string.Equals(_remoteExitHost, listenHost, StringComparison.Ordinal)
            && _remoteExitPort == listenPort
            && string.Equals(_remoteTunnelToken, tunnelToken, StringComparison.Ordinal))
        {
            return;
        }

        _remoteExitHost = listenHost;
        _remoteExitPort = listenPort;
        _remoteTunnelToken = tunnelToken;
        _transport?.Use(new RemoteExitProxyDialer(listenHost, listenPort, tunnelToken));
    }

    private void ClearRemoteTransport()
    {
        _remoteExitHost = null;
        _remoteExitPort = null;
        _remoteTunnelToken = null;
        if (!_weAreExit)
        {
            _transport?.Clear();
        }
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
