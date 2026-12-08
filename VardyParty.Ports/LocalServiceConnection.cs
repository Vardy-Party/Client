namespace VardyParty.Ports;

/// <summary>
/// Identifies this app process to the local-service. The phone and the PC
/// share an Auth0 subject, so a browser cannot be keyed by that subject.
/// One id is created when the process starts and sent on every local-service call.
/// </summary>
public sealed class LocalServiceConnection
{
    public const string HeaderName = "X-Vardy-Connection";

    /// <summary>
    /// Sent as "0" on play calls while Use VPN is off on this device, so LocalService serves
    /// them directly instead of failing closed for another device's VPN claim. Never sent
    /// while VPN is wanted (absent means "wants VPN", which is also what old clients get).
    /// </summary>
    public const string VpnHeaderName = "X-Vardy-Vpn";

    public string Id { get; } = Guid.NewGuid().ToString("N");

    private readonly object _gate = new();
    private bool _wantsVpn = true;
    private TaskCompletionSource _routeChanged = NewRouteSignal();

    /// <summary>Whether Use VPN is on for this device. Starts on (fail closed) until the VPN settings load.</summary>
    public bool WantsVpn
    {
        get
        {
            lock (_gate)
                return _wantsVpn;
        }

        set
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                if (_wantsVpn == value)
                    return;

                _wantsVpn = value;
                previous = _routeChanged;
                _routeChanged = NewRouteSignal();
            }

            previous.TrySetResult();
        }
    }

    /// <summary>
    /// Completes the next time <see cref="WantsVpn"/> changes. A harvest waiter watches it so a
    /// route flip wakes it, and it re-checks the route it started under.
    /// </summary>
    public Task RouteChanged
    {
        get
        {
            lock (_gate)
                return _routeChanged.Task;
        }
    }

    private static TaskCompletionSource NewRouteSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
