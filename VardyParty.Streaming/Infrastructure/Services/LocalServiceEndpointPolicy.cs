using System.Runtime.CompilerServices;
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
/// <item>A service that only offers plain HTTP is ignored. New clients are HTTPS-only and
/// never send a credential over plain HTTP, pinned or not. First contact is always a
/// credential-free TLS handshake.</item>
/// </list>
/// </summary>
internal static class LocalServiceEndpointPolicy
{
    public delegate Task<string?> CertificateProbe(string host, int port, CancellationToken cancellationToken);

    /// <summary>
    /// Refusals already warned about, per trust store. A refused service answers every discovery, so without
    /// this the same warning repeats every few seconds (Client#215). A host that is accepted is forgotten, and
    /// the set is bounded so replies inventing new certificates cannot grow it.
    /// </summary>
    private static readonly ConditionalWeakTable<object, HashSet<string>> Warned = new();

    private const int MaxRemembered = 32;

    private static LogLevel RefusalLevel(object scope, string host, string refusal)
    {
        var warned = Warned.GetValue(scope, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (warned)
        {
            if (warned.Count >= MaxRemembered)
            {
                warned.Clear();
            }

            return warned.Add($"{host}|{refusal}") ? LogLevel.Warning : LogLevel.Debug;
        }
    }

    private static void ForgetRefusals(object scope, string host)
    {
        if (Warned.TryGetValue(scope, out var warned))
        {
            lock (warned)
            {
                warned.RemoveWhere(entry => entry.StartsWith(host + "|", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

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
        if (httpsPort <= 0)
        {
            // New clients never use the deprecated plain-HTTP listener, pinned or not.
            // Discovery keeps reading so a later HTTPS responder can still be chosen.
            trust?.NoteRefusal(LocalServiceTls.HttpOnlyMessage);
            logger.Log(
                RefusalLevel((object?)trust ?? logger, host, "http-only"),
                "[LocalLanPlay] Ignored {Host}: it offers plain HTTP only. This client is HTTPS-only; update the local-service.",
                host);
            return null;
        }

        if (trust is null)
        {
            return $"https://{host}:{httpsPort}";
        }

        var presented = await probe(host, httpsPort, cancellationToken).ConfigureAwait(false);
        if (presented is null)
        {
            logger.Log(
                RefusalLevel(trust, host, "no-handshake"),
                "[LocalLanPlay] No TLS handshake with {Host}:{Port}; ignoring this responder",
                host, httpsPort);
            return null;
        }

        if (trust.Pin is { } pin)
        {
            if (string.Equals(pin.Sha256, presented, StringComparison.OrdinalIgnoreCase))
            {
                ForgetRefusals(trust, host);
                trust.RememberHost(host);
                trust.NoteAccepted();
                return $"https://{host}:{httpsPort}";
            }

            trust.NoteRefusal(
                "The local-service certificate changed. If you reinstalled the local-service, reset trust in settings.");
            logger.Log(
                RefusalLevel(trust, host, $"changed|{presented}|{pin.Sha256}"),
                "[LocalLanPlay] {Host} presented certificate {Presented}, not the trusted {Trusted}; refusing it",
                host, presented, pin.Sha256);
            return null;
        }

        if (LocalServiceTls.IsFingerprint(advertisedSha256)
            && !string.Equals(advertisedSha256, presented, StringComparison.OrdinalIgnoreCase))
        {
            trust.NoteRefusal("The local-service certificate does not match the fingerprint it announced; not trusting it.");
            logger.Log(
                RefusalLevel(trust, host, $"mismatch|{advertisedSha256}|{presented}"),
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
        if (trust.Pin is { } now && string.Equals(now.Sha256, presented, StringComparison.OrdinalIgnoreCase))
        {
            ForgetRefusals(trust, host);
            trust.RememberHost(host);
            trust.NoteAccepted();
            return $"https://{host}:{httpsPort}";
        }

        return null;
    }
}
