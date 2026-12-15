namespace VardyParty.Ports;

/// <summary>
/// Looks for the local-service again from scratch: forgets the endpoint this device
/// learned and runs the normal discovery. It never trusts or pins anything itself;
/// the certificate pin is learned only on the next HTTPS contact, as before.
/// </summary>
public interface ILocalServiceRediscovery
{
    /// <summary>
    /// Runs a fresh discovery. Returns true when a local-service answered, false when
    /// discovery gave up. Throws <see cref="OperationCanceledException"/> only for the caller's token.
    /// </summary>
    Task<bool> RediscoverAsync(CancellationToken cancellationToken = default);
}
