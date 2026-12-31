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

    /// <summary>Use VPN has been off at some time since the app started, so traffic has gone direct.</summary>
    public bool HasSentDirect
    {
        get
        {
            lock (_gate)
                return _sentDirect;
        }
    }

    private bool _sentDirect;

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
                _sentDirect |= !value;
                previous = _routeChanged;
                _routeChanged = NewRouteSignal();
            }

            previous.TrySetResult();
        }
    }

    /// <summary>
    /// Completes the next time <see cref="WantsVpn"/> or <see cref="ExitGeneration"/> changes. A harvest waiter watches it so a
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

    /// <summary>
    /// How many times this device's traffic has been given a new way out (another tunnel, another exit, or
    /// direct). A link resolved under an earlier number can be tied to the earlier exit's address.
    /// </summary>
    public int ExitGeneration => Volatile.Read(ref _exitGeneration);

    private int _exitGeneration;

    /// <summary>Raised after <see cref="ExitGeneration"/> moves.</summary>
    public event Action? ExitChanged;

    /// <summary>Raised when this device's traffic has just been blocked: no new way out yet.</summary>
    public event Action? RouteBlocked;

    public void NoteExitChanged()
    {
        TaskCompletionSource previous;
        lock (_gate)
        {
            Interlocked.Increment(ref _exitGeneration);
            previous = _routeChanged;
            _routeChanged = NewRouteSignal();
        }

        previous.TrySetResult();
        ExitChanged?.Invoke();
    }

    public void NoteRouteBlocked() => RouteBlocked?.Invoke();

    private static TaskCompletionSource NewRouteSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
