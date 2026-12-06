using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace VardyParty.Hosting;

/// <summary>
/// Per-session self-signed certificate for the LAN exit proxy, and the
/// SHA-256 fingerprint used to pin it. The fingerprint is published by
/// LocalService on the Auth0-protected <c>GET /vpn</c> response; callers
/// send credentials only after the TLS handshake has pinned that cert.
/// </summary>
public static class VpnExitTls
{
    public const string TlsHostName = "vardy-party-exit";

    public static X509Certificate2 CreateSessionCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=" + TlsHostName,
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(30));
        return OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), (string?)null, X509KeyStorageFlags.Exportable)
            : cert;
    }

    /// <summary>Lowercase hex SHA-256 of the certificate DER.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Fingerprint(certificate.RawData);

    public static string Fingerprint(byte[] certificateDer) =>
        Convert.ToHexString(SHA256.HashData(certificateDer)).ToLowerInvariant();

    public static bool FingerprintEquals(X509Certificate? certificate, string expectedHex)
    {
        if (certificate is null || string.IsNullOrWhiteSpace(expectedHex))
        {
            return false;
        }

        var actual = Fingerprint(certificate.GetRawCertData());
        var expected = expectedHex.Trim();
        if (actual.Length != expected.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actual),
            System.Text.Encoding.ASCII.GetBytes(expected.ToLowerInvariant()));
    }

    public static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate) =>
        new()
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        };

    public static SslClientAuthenticationOptions ClientOptions(string pinSha256Hex) =>
        new()
        {
            TargetHost = TlsHostName,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
                FingerprintEquals(cert, pinSha256Hex)
        };
}

/// <summary>Whether a presented Bearer value may use the LAN exit proxy.</summary>
public interface IVpnProxyAuthenticator
{
    Task<bool> AcceptAsync(string bearer, CancellationToken cancellationToken);
}

/// <summary>Test and simple fixed-secret authenticator. Production uses Auth0 via LocalService.</summary>
public sealed class FixedVpnProxyAuthenticator(string expected) : IVpnProxyAuthenticator
{
    private volatile string _expected = expected;

    public void UseToken(string token) => _expected = token ?? "";

    public Task<bool> AcceptAsync(string bearer, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var expected = _expected;
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(bearer))
        {
            return Task.FromResult(false);
        }

        var presented = System.Text.Encoding.UTF8.GetBytes(bearer);
        var want = System.Text.Encoding.UTF8.GetBytes(expected);
        return Task.FromResult(
            presented.Length == want.Length && CryptographicOperations.FixedTimeEquals(presented, want));
    }
}
