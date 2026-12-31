namespace VardyParty.Streaming;

/// <summary>
/// What the app knows about its one LocalService, shared by every <see cref="LocalLanPlayService"/>
/// instance through <see cref="V2HarvestHub"/> (a typed client: DI makes a new one for the resolver,
/// <c>ApiService</c>, the prewarmer and the rediscovery adapter). The endpoint cache, the instance
/// the last accepted announcement named and the loss epoch live here so every instance reads the same
/// truth. A harvest is shared through the hub; its <see cref="Identity"/> must be shared the same way,
/// or two instances disagree for the life of the process and each retires (cancels) the other's
/// harvest on every call, which is the <c>POST /v2</c> thrash the hub exists to prevent.
/// </summary>
internal sealed class SharedLocalServiceState
{
    private readonly object _gate = new();
    private string? _instance;
    private int _epoch;
    /// <summary>The last discovery found no service, and that has been logged (Client#215).</summary>
    public volatile bool DiscoveryMissing;

    private bool _trustResetsKnown;
    private long _trustResetsSeen;
    private int _connectionFailures;

    public SharedLocalServiceState(TimeSpan endpointTtl, TimeSpan failureBackoff) =>
        Endpoints = new LocalServiceEndpointCache(endpointTtl, failureBackoff);

    /// <summary>The learned endpoint (with its last-good fallback) every instance resolves through.</summary>
    public LocalServiceEndpointCache Endpoints { get; }

    /// <summary>
    /// Calls to LocalService in a row that got no answer, counted across every instance: it decides when the
    /// shared endpoint is forgotten (Client#462).
    /// </summary>
    public int ConnectionFailures => Volatile.Read(ref _connectionFailures);

    public int CountConnectionFailure() => Interlocked.Increment(ref _connectionFailures);

    /// <summary>The service answered, or the run is to start again from none.</summary>
    public void ClearConnectionFailures() => Interlocked.Exchange(ref _connectionFailures, 0);

    /// <summary>
    /// Which LocalService a harvest was minted by: the endpoint in use, the instance id its accepted
    /// announcement named, and the loss epoch. Unknown parts stay empty and are still compared: with no
    /// advertised instance id (an older LocalService) the identity is endpoint plus epoch, and a restart
    /// on the same endpoint that the Client never sees as a loss is bounded only by
    /// <see cref="V2HarvestSession.VerdictMemory"/>. No protocol marker exists for it; none is invented.
    /// </summary>
    public string Identity
    {
        get
        {
            // One lock for the whole snapshot so a reader never sees a new instance with an old epoch.
            lock (_gate)
            {
                return $"{Endpoints.LastGood}|{_instance}|{_epoch}";
            }
        }
    }

    /// <summary>
    /// Records the instance id of the announcement the endpoint policy ACCEPTED, together with the
    /// endpoint it chose. Called only after a non-null choice, so a refused host, a cleartext-only
    /// reply or a second LAN host that was not chosen can never change the identity.
    /// </summary>
    public void NoteAccepted(string? instanceId)
    {
        var normalized = string.IsNullOrWhiteSpace(instanceId) ? null : instanceId.Trim();
        lock (_gate)
        {
            _instance = normalized;
        }
    }

    /// <summary>The service moved to <paramref name="endpoint"/>: a new epoch, and it is the endpoint now.</summary>
    public void Moved(string endpoint, DateTimeOffset now)
    {
        lock (_gate)
        {
            _epoch++;
            Endpoints.Remember(endpoint, now);
        }
    }

    /// <summary>The endpoint is forgotten (lost, reset, rediscovery): a new epoch for every instance.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _epoch++;
            Endpoints.Invalidate();
        }
    }

    /// <summary>
    /// Records the trust reset count an instance was built with. Only the first caller sets the baseline
    /// (a later instance, built after a reset, must not hide it from instances built before).
    /// </summary>
    public void RegisterTrustResetBaseline(long resets)
    {
        lock (_gate)
        {
            if (_trustResetsKnown)
                return;
            _trustResetsKnown = true;
            _trustResetsSeen = resets;
        }
    }

    /// <summary>
    /// Reports the trust reset count an instance saw. Returns true exactly once per reset across all
    /// instances, so one reset forgets the endpoint once and an instance that was built before it cannot
    /// forget an endpoint another instance has just rediscovered.
    /// </summary>
    public bool ObserveTrustResets(long resets)
    {
        lock (_gate)
        {
            if (!_trustResetsKnown)
            {
                // Nobody registered a baseline: the first look is the baseline.
                _trustResetsKnown = true;
                _trustResetsSeen = resets;
                return false;
            }

            if (_trustResetsSeen == resets)
                return false;

            _trustResetsSeen = resets;
            return true;
        }
    }
}
