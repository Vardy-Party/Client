using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Chooses the base URL for a LocalService that answered a discovery broadcast. The broadcast is
/// unauthenticated, so nothing in it is trusted on its own:
/// <list type="bullet">
/// <item>HTTPS is learned by a credential-free TLS handshake. With no pin yet the certificate is
/// pinned on first contact (and must match the fingerprint the reply advertised, when it
/// advertised one); with a pin, only that certificate is accepted.</item>
/// <item>Once a pin exists a service that only offers plain HTTP is refused. There is no downgrade.</item>
/// <item>A LocalService that predates HTTPS is used over plain HTTP only while no pin exists.</item>
/// </list>
/// </summary>
internal static class LocalServiceEndpointPolicy
{
    public delegate Task<string?> CertificateProbe(string host, int port, CancellationToken cancellationToken);

    public static async Task<string?> ChooseAsync(
        string host,
        int httpPort,
        int httpsPort,
        string? advertisedSha256,
        string? instanceId,
        ILocalServiceTrust? trust,
        CertificateProbe probe,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (trust is null)
        {
            return $"http://{host}:{httpPort}";
        }

        if (httpsPort <= 0)
        {
            if (trust.IsPinned)
            {
                trust.NoteRefusal(LocalServiceTls.DowngradeMessage + " This local-service only offers HTTP; update it.");
                logger.LogWarning(
                    "[LocalLanPlay] Ignored {Host}: it offers plain HTTP only, and this device trusts an HTTPS local-service (no downgrade)",
                    host);
                return null;
            }

            logger.LogWarning(
                "[LocalLanPlay] {Host} is a local-service without HTTPS; using plain HTTP. Update the local-service to get HTTPS.",
                host);
            return $"http://{host}:{httpPort}";
        }

        var presented = await probe(host, httpsPort, cancellationToken).ConfigureAwait(false);
        if (presented is null)
        {
            logger.LogWarning("[LocalLanPlay] No TLS handshake with {Host}:{Port}; ignoring this responder", host, httpsPort);
            return null;
        }

        if (trust.Pin is { } pin)
        {
            if (string.Equals(pin.Sha256, presented, StringComparison.OrdinalIgnoreCase))
            {
                return $"https://{host}:{httpsPort}";
            }

            trust.NoteRefusal(
                "The local-service certificate changed. If you reinstalled the local-service, reset trust in settings.");
            logger.LogWarning(
                "[LocalLanPlay] {Host} presented certificate {Presented}, not the trusted {Trusted}; refusing it",
                host, presented, pin.Sha256);
            return null;
        }

        if (LocalServiceTls.IsFingerprint(advertisedSha256)
            && !string.Equals(advertisedSha256, presented, StringComparison.OrdinalIgnoreCase))
        {
            trust.NoteRefusal("The local-service certificate does not match the fingerprint it announced; not trusting it.");
            logger.LogWarning(
                "[LocalLanPlay] {Host} announced certificate {Advertised} but presented {Presented}; not pinning",
                host, advertisedSha256, presented);
            return null;
        }

        if (trust.Trust(presented, instanceId))
        {
            logger.LogInformation(
                "[LocalLanPlay] Trusting local-service {Instance} at {Host} on first contact (certificate {Sha256})",
                instanceId ?? "(unnamed)", host, presented);
        }

        // Another discovery may have won the race to pin a different certificate.
        return trust.Pin is { } now && string.Equals(now.Sha256, presented, StringComparison.OrdinalIgnoreCase)
            ? $"https://{host}:{httpsPort}"
            : null;
    }
}
