namespace VardyParty.Ports;

/// <summary>
/// Looks for the local-service again from scratch: forgets the endpoint this device
/// learned (for every consumer in the app, the learned endpoint is shared) and runs the
/// normal discovery. Discovery is the ordinary endpoint policy, so it trusts on first use,
/// same as before: when no certificate is pinned (after a reset), the first local-service
/// that answers over HTTPS is pinned during this call, not at the next stream request.
/// A refused, plain-HTTP-only or absent reply pins nothing.
/// </summary>
public interface ILocalServiceRediscovery
{
    /// <summary>
    /// Runs a fresh discovery. Returns true when a local-service answered, false when
    /// discovery gave up. Throws <see cref="OperationCanceledException"/> only for the caller's token.
    /// </summary>
    Task<bool> RediscoverAsync(CancellationToken cancellationToken = default);
}
