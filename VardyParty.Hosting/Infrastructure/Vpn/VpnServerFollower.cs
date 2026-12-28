using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>The coordinator's side of moving this device's running tunnel to another server.</summary>
public interface IVpnServerSwitch
{
    /// <summary>
    /// The profile of the tunnel this device runs and has proven, or null: Use VPN off, not
    /// connected, or watching through another device's exit.
    /// </summary>
    string? OwnTunnelProfile { get; }

    /// <summary>Other devices relaying through this device's exit.</summary>
    int ExitClientCount { get; }

    event Action? Changed;

    /// <summary>
    /// Restarts this device's tunnel on <paramref name="moved"/>, traffic blocked meanwhile. Does
    /// nothing unless it still runs <paramref name="running"/> and <paramref name="stillWanted"/>
    /// holds. Never turns Use VPN on or saves a choice.
    /// </summary>
    Task SwitchServerAsync(string running, string moved, Func<bool> stillWanted, CancellationToken cancellationToken = default);
}

/// <summary>The provider's public relay list.</summary>
public interface IVpnRelayList
{
    /// <summary>Null when it has not been read and cannot be read through the VPN now.</summary>
    Task<IReadOnlyList<MullvadRelay>?> GetRelaysAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies the account's best VPN server (Client#424) to this device's own tunnel. It moves only
/// while nothing is playing, no Find runs and no other device relays through this one. It does
/// nothing when the viewer picked a profile by hand, when there is no recommendation, or when the
/// name is not in the provider's list.
/// </summary>
public sealed class VpnServerFollower : IVpnServerChoice, IDisposable
{
    /// <summary>How often the recommendation is asked for, and how long an answer is used.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>A server that was tried is not tried again for this long, so a failed move cannot loop.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private readonly IBestVpnServerApi _api;
    private readonly IVpnRelayList _relays;
    private readonly IVpnServerSwitch? _tunnel;
    private readonly IVpnProfileStore _profiles;
    private readonly IVpnUsePreferencesStore _preferences;
    private readonly ViewingActivity _activity;
    private readonly ILogger<VpnServerFollower> _logger;
    private readonly IVpnProfileLibrary? _library;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopped = new();
    private string? _answer;
    private DateTimeOffset _answeredAt = DateTimeOffset.MinValue;
    private string? _tried;
    private DateTimeOffset _triedAt = DateTimeOffset.MinValue;
    private int _started;
    private int _disposed;

    public VpnServerFollower(
        IBestVpnServerApi api,
        IVpnRelayList relays,
        IVpnServerSwitch? tunnel,
        IVpnProfileStore profiles,
        IVpnUsePreferencesStore preferences,
        ViewingActivity activity,
        ILogger<VpnServerFollower> logger,
        IVpnProfileLibrary? library = null,
        TimeProvider? time = null)
    {
        _api = api;
        _relays = relays;
        _tunnel = tunnel;
        _profiles = profiles;
        _preferences = preferences;
        _activity = activity;
        _logger = logger;
        _library = library;
        _time = time ?? TimeProvider.System;
    }

    public bool PickedByHand => _preferences.LoadServerPickedByHand();

    public event Action? Changed;

    public void Start()
    {
        if (_tunnel is null || Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _tunnel.Changed += Wake;
        _activity.BecameIdle += Wake;
        _ = RunAsync(_stopped.Token);
    }

    public async Task NoteProfilePickedByHandAsync(string conf, CancellationToken cancellationToken = default)
    {
        var current = await _profiles.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(current) || VpnProfileLibrary.Same(current, conf))
        {
            return;
        }

        _preferences.SaveServerPickedByHand(true);
        Changed?.Invoke();
    }

    public Task ChooseAutomaticAsync(CancellationToken cancellationToken = default)
    {
        _preferences.SaveServerPickedByHand(false);
        _tried = null;
        Changed?.Invoke();
        Wake();
        return Task.CompletedTask;
    }

    /// <summary>One look at the recommendation, moving the tunnel if everything allows it.</summary>
    internal async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_tunnel?.OwnTunnelProfile is not { } running || !MayMove())
            {
                return;
            }

            var now = _time.GetUtcNow();
            if (now - _answeredAt >= RefreshInterval)
            {
                _answer = await _api.GetAsync(cancellationToken).ConfigureAwait(false);
                _answeredAt = now;
            }

            var server = _answer;
            if (string.IsNullOrWhiteSpace(server)
                || (string.Equals(server, _tried, StringComparison.OrdinalIgnoreCase) && now - _triedAt < RetryAfter))
            {
                return;
            }

            var relays = await _relays.GetRelaysAsync(cancellationToken).ConfigureAwait(false);
            if (relays is null || WireGuardPeerSwap.Move(running, relays, server) is not { } moved)
            {
                return;
            }

            using var hold = _activity.TryBeginSwitch();
            if (hold is null)
            {
                return;
            }

            _tried = server;
            _triedAt = now;
            if (_library is not null)
            {
                // The saved entry keeps its name and its own server, and knows this one is it too.
                await _library.KeepServerVariantAsync(running, moved, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Moving the VPN to the recommended server {Server}", VpnLogText.Clean(server));
            await _tunnel.SwitchServerAsync(running, moved, MayMove, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _checking.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_tunnel is not null)
        {
            _tunnel.Changed -= Wake;
        }

        _activity.BecameIdle -= Wake;
        _stopped.Cancel();
    }

    private bool MayMove() => !PickedByHand && _tunnel is { ExitClientCount: 0 };

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already due.
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                try
                {
                    await CheckAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Following the recommended VPN server failed ({ExceptionType})", ex.GetType().Name);
                }

                await _wake.WaitAsync(RefreshInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
