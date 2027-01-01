using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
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

    /// <summary>
    /// A LocalService is fetching through this device's exit: a relay it asked for moved data
    /// recently, or it holds a connection to the exit proxy from this device's own address.
    /// </summary>
    bool LocalServiceUsingExit { get; }

    event Action? Changed;

    /// <summary>
    /// Restarts this device's tunnel on <paramref name="moved"/>, traffic blocked meanwhile. Does
    /// nothing unless it still runs <paramref name="running"/> and <paramref name="stillWanted"/>
    /// holds. Returns once the new route has carried traffic, or after a bounded wait has put
    /// <paramref name="running"/> back; <paramref name="moved"/> is saved only once it is proven.
    /// Never turns Use VPN on or saves a choice. False when the new server was not judged: the tunnel
    /// was not restarted on it, or it was turned off or replaced before traffic did or did not get through.
    /// </summary>
    Task<bool> SwitchServerAsync(string running, string moved, Func<bool> stillWanted, CancellationToken cancellationToken = default);
}

/// <summary>The provider's public relay list.</summary>
public interface IVpnRelayList
{
    /// <summary>Null when it has not been read and cannot be read now.</summary>
    Task<IReadOnlyList<MullvadRelay>?> GetRelaysAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies the best VPN server (Client#424) to this device's own tunnel, as soon as it is told
/// (Client#456). It moves only while nothing is playing and no other device relays through this one; a
/// Find that runs is run again on the new server. It does
/// nothing when the viewer picked a profile by hand, when there is no recommendation, or when the
/// name is not in the provider's list. It asks every <see cref="RefreshInterval"/>, and at once when the
/// presence socket announces a saved server (Client#455).
/// </summary>
public sealed class VpnServerFollower : IVpnServerChoice, IDisposable
{
    /// <summary>How often the recommendation is asked for, and how long an answer is used.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    /// <summary>A server that was tried is not tried again for this long, so a failed move cannot loop.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after a version is first seen an older answer, or one without a version, is ignored
    /// (Client#466): the API's 5 minute override window, and 2 minutes for KV to propagate.
    /// </summary>
    public static readonly TimeSpan OlderAnswerIgnoredFor = TimeSpan.FromMinutes(7);

    /// <summary>
    /// How often a held-back move is looked at again (Client#457): nothing announces that a
    /// local-service stopped using the exit.
    /// </summary>
    internal static readonly TimeSpan HeldRecheck = TimeSpan.FromSeconds(30);

    private string? _waiting;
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
    private readonly VpnServerMemory _tries;
    private int _started;
    private int _disposed;
    private int _handPicking;
    private readonly ChangeVersions _versions;
    private readonly object _announcedGate = new();
    private long _announced; // guarded by _announcedGate, as are the next three
    private int _asks;
    private DateTimeOffset _askAgainAt = DateTimeOffset.MinValue;
    private ITimer? _askAgain;

    /// <summary>Whether there is a tunnel to move (false: the head's coordinator cannot switch).</summary>
    internal bool FollowsATunnel => _tunnel is not null;

    internal ChangeVersions Versions => _versions;

    public VpnServerFollower(
        IBestVpnServerApi api,
        IVpnRelayList relays,
        IVpnServerSwitch? tunnel,
        IVpnProfileStore profiles,
        IVpnUsePreferencesStore preferences,
        ViewingActivity activity,
        ILogger<VpnServerFollower> logger,
        IVpnProfileLibrary? library = null,
        TimeProvider? time = null,
        ChangeVersions? versions = null,
        VpnServerMemory? tries = null)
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
        _versions = versions ?? new ChangeVersions(_time);
        _tries = tries ?? new VpnServerMemory();
    }

    public bool PickedByHand => _preferences.LoadServerPickedByHand();

    public string? Waiting => Volatile.Read(ref _waiting);

    public event Action? Changed;

    public void Start()
    {
        if (_tunnel is null || Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _tunnel.Changed += Wake;
        _activity.MoveUnblocked += Wake;
        _ = RunAsync(_stopped.Token);
    }

    public async Task SupplyHandPickedAsync(string conf, Func<Task> apply, CancellationToken cancellationToken = default)
    {
        var previous = await LoadSavedAsync(cancellationToken).ConfigureAwait(false);
        // Nothing moves while the pick is being applied, before it is recorded.
        Interlocked.Increment(ref _handPicking);
        try
        {
            await apply().ConfigureAwait(false);
            var applied = await LoadSavedAsync(cancellationToken).ConfigureAwait(false);
            // A pick that did not take was rolled back: the saved profile is not the picked one.
            if (string.IsNullOrWhiteSpace(previous)
                || string.IsNullOrWhiteSpace(applied)
                || VpnProfileLibrary.Same(previous, conf)
                || !VpnProfileLibrary.Same(applied, conf))
            {
                return;
            }

            _preferences.SaveServerPickedByHand(true);
            Changed?.Invoke();
        }
        finally
        {
            Interlocked.Decrement(ref _handPicking);
            Wake();
        }
    }

    public void Announced(long version)
    {
        if (version <= _versions.Reported(ChangeVersions.VpnBestServer))
        {
            return;
        }

        lock (_announcedGate)
        {
            // Told again after giving up (the socket reconnected): ask again.
            if (version > _announced || _asks > ChangeVersions.RetryDelays.Count)
            {
                _announced = Math.Max(version, _announced);
                _asks = 0;
                _askAgainAt = DateTimeOffset.MinValue;
            }
        }

        Wake();
    }

    public Task ChooseAutomaticAsync(CancellationToken cancellationToken = default)
    {
        _preferences.SaveServerPickedByHand(false);
        _tries.Clear();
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
            if (_tunnel?.OwnTunnelProfile is not { } running
                || PickedByHand
                || Volatile.Read(ref _handPicking) != 0)
            {
                SetWaiting(null);
                return;
            }

            var now = _time.GetUtcNow();
            long announced;
            bool askForAnnounced;
            lock (_announcedGate)
            {
                announced = _announced;
                askForAnnounced = announced > _versions.Reported(ChangeVersions.VpnBestServer)
                    && _asks <= ChangeVersions.RetryDelays.Count
                    && now >= _askAgainAt;
            }

            if (askForAnnounced || now - _answeredAt >= RefreshInterval)
            {
                Keep(await _api.GetAsync(cancellationToken).ConfigureAwait(false));
                _answeredAt = now;
                NoteAsked(announced, now);
            }

            // Still asking for an announced server: what there is may be the one before it.
            if (StillAsking())
            {
                return;
            }

            var server = _answer;
            if (string.IsNullOrWhiteSpace(server))
            {
                SetWaiting(null);
                return;
            }

            var relays = await _relays.GetRelaysAsync(cancellationToken).ConfigureAwait(false);
            if (relays is null)
            {
                return;
            }

            if (WireGuardPeerSwap.Move(running, relays, server) is not { } moved)
            {
                SetWaiting(null);
                return;
            }

            if (_tries.TriedRecently(server, now))
            {
                SetWaiting(Held(relays, server, "it did not work just now and will be tried again later"));
                return;
            }

            // Read before the switch stops the Find.
            var searching = _activity.IsSearching;
            // Client#457: a move that is held back says so, and why.
            using var hold = !_activity.IsPlaying && MayMove(searching) ? _activity.TryBeginSwitch() : null;
            if (hold is null)
            {
                SetWaiting(Held(relays, server,
                    _activity.IsPlaying ? "something is playing"
                    : !MayMove(searching) ? HeldBy()
                    : "it could not be changed just now and will be tried again"));
                return;
            }

            SetWaiting(null);

            if (_library is not null)
            {
                // The saved entry keeps its name and its own server, and knows this one is it too.
                await _library.KeepServerVariantAsync(running, moved, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Moving the VPN to the recommended server {Server}", VpnLogText.Clean(server));
            var notTried = _tries.Note(server, now);
            if (!await _tunnel.SwitchServerAsync(running, moved, () => MayMove(searching), cancellationToken).ConfigureAwait(false))
            {
                // Not judged (the viewer acted, or the claim could not be read): not tried, still waiting.
                notTried();
                SetWaiting(_tunnel.OwnTunnelProfile is null || PickedByHand
                    ? null
                    : Held(relays, server, MayMove(searching)
                        ? "it could not be changed just now and will be tried again"
                        : HeldBy()));
            }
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

        _activity.MoveUnblocked -= Wake;
        _stopped.Cancel();
        lock (_announcedGate)
        {
            _askAgain?.Dispose();
        }
    }

    /// <summary>
    /// An answer older than one already used, or with no version once one is known, may be stale
    /// (API#139): the previous answer stands, for <see cref="OlderAnswerIgnoredFor"/>. A request that got
    /// no answer never replaces an answer that carried a version.
    /// </summary>
    private void Keep(BestVpnServerAnswer answer)
    {
        if ((answer.Unread && _versions.Reported(ChangeVersions.VpnBestServer) > 0)
            || _versions.IsOlderThanRecent(ChangeVersions.VpnBestServer, answer.Version, OlderAnswerIgnoredFor))
        {
            return;
        }

        _answer = answer.Server;
        if (answer.Version > 0)
        {
            _versions.Report(new Dictionary<string, long> { [ChangeVersions.VpnBestServer] = answer.Version });
        }
    }

    private bool StillAsking()
    {
        lock (_announcedGate)
        {
            return _announced > _versions.Reported(ChangeVersions.VpnBestServer)
                && _asks <= ChangeVersions.RetryDelays.Count;
        }
    }

    /// <summary>While the answer is older than the announced server, or says no version, plans the next ask.</summary>
    private void NoteAsked(long announced, DateTimeOffset now)
    {
        lock (_announcedGate)
        {
            // Something newer was announced meanwhile: that one is already due.
            if (announced != _announced || announced <= _versions.Reported(ChangeVersions.VpnBestServer))
            {
                return;
            }

            if (++_asks > ChangeVersions.RetryDelays.Count)
            {
                return;
            }

            var delay = ChangeVersions.RetryDelays[_asks - 1];
            _askAgainAt = now + delay;
            _askAgain?.Dispose();
            _askAgain = _time.CreateTimer(_ => Wake(), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private string HeldBy() =>
        _tunnel is { ExitClientCount: > 0 } ? "other devices are using this VPN"
        : "the local service is using this VPN";

    private static string Held(IReadOnlyList<MullvadRelay> relays, string server, string reason)
    {
        var relay = relays.FirstOrDefault(r => string.Equals(r.Hostname, server.Trim(), StringComparison.OrdinalIgnoreCase));
        var label = relay is null
            ? server
            : new VpnExitDescription(null, null, relay.Hostname, relay.City, relay.Country).ExitLabel;
        return "Recommended VPN server " + label + " is not in use yet: " + reason + ".";
    }

    private void SetWaiting(string? waiting)
    {
        if (string.Equals(Interlocked.Exchange(ref _waiting, waiting), waiting, StringComparison.Ordinal))
        {
            return;
        }

        if (waiting is not null)
        {
            _logger.LogInformation("{Waiting}", VpnLogText.Clean(waiting));
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// While this device's own Find runs, the local-service's use of the exit is that Find, which is run
    /// again; a device that uses the VPN itself is counted in <see cref="IVpnServerSwitch.ExitClientCount"/>.
    /// </summary>
    private bool MayMove(bool searching) =>
        !PickedByHand
        && Volatile.Read(ref _handPicking) == 0
        && _tunnel is { ExitClientCount: 0 }
        && (searching || !_tunnel.LocalServiceUsingExit);

    private async Task<string?> LoadSavedAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _profiles.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // The pick is still applied; it is only not recorded as a hand pick.
            _logger.LogWarning("Reading the saved VPN profile failed ({ExceptionType})", ex.GetType().Name);
            return null;
        }
    }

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

                using var due = _time.CreateTimer(
                    _ => Wake(), null, Waiting is null ? RefreshInterval : HeldRecheck, Timeout.InfiniteTimeSpan);
                await _wake.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
