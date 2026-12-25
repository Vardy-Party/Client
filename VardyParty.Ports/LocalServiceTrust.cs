using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace VardyParty.Ports;

/// <summary>
/// The LocalService this device trusts: the SHA-256 of its TLS certificate. Trust is
/// recorded the first time this device connects over HTTPS and then only changes when
/// the user resets it (<see cref="ILocalServiceTrust.Reset"/>).
/// </summary>
public sealed record LocalServicePin(string Sha256, string? InstanceId, DateTimeOffset TrustedAtUtc);

/// <summary>Persists the single <see cref="LocalServicePin"/>. Heads plug in MAUI Preferences or a file.</summary>
public interface ILocalServiceTrustStore
{
    LocalServicePin? Load();

    /// <summary>Saves the pin; <c>null</c> forgets it.</summary>
    void Save(LocalServicePin? pin);
}

/// <summary>Non-persistent store (tests, heads without storage).</summary>
public sealed class InMemoryLocalServiceTrustStore : ILocalServiceTrustStore
{
    private LocalServicePin? _pin;

    public LocalServicePin? Load() => _pin;

    public void Save(LocalServicePin? pin) => _pin = pin;
}

/// <summary>JSON-file store for the pin (Linux desktop head).</summary>
public sealed class FileLocalServiceTrustStore(string path) : ILocalServiceTrustStore
{
    private readonly object _gate = new();

    public LocalServicePin? Load()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(path)
                    ? JsonSerializer.Deserialize<LocalServicePin>(File.ReadAllText(path))
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // An unreadable pin must not silently become "trust whatever answers next":
                // keep it unreadable-as-pinned with an impossible value so every connection is refused
                // until the user resets trust.
                System.Diagnostics.Trace.TraceWarning($"Local service pin at '{path}' is unreadable: {ex.GetType().Name}");
                return new LocalServicePin(LocalServiceTls.UnreadablePin, null, DateTimeOffset.MinValue);
            }
        }
    }

    public void Save(LocalServicePin? pin)
    {
        lock (_gate)
        {
            if (pin is null)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(pin));
            File.Move(temp, path, overwrite: true);
        }
    }
}

/// <summary>
/// What this device trusts about the LAN LocalService. The pin is learned on first
/// contact (<see cref="Trust"/>) and never changes on its own: a different certificate is
/// refused until the user calls <see cref="Reset"/>.
/// </summary>
public interface ILocalServiceTrust
{
    /// <summary>The trusted identity, or null while none has been learned.</summary>
    LocalServicePin? Pin { get; }

    bool IsPinned { get; }

    /// <summary>True only when a pin exists and <paramref name="certificate"/> is that certificate.</summary>
    bool Matches(X509Certificate? certificate);

    /// <summary>Records the first-contact identity. Does nothing when a pin already exists.</summary>
    bool Trust(string sha256, string? instanceId);

    /// <summary>Explicit user action: forget the pin so the next HTTPS contact is trusted afresh.</summary>
    void Reset();

    /// <summary>Counts <see cref="Reset"/> calls so callers can drop endpoints learned under an older trust.</summary>
    long ResetCount { get; }

    /// <summary>Why the last connection was refused (certificate changed, downgrade), or null. For status UI.</summary>
    string? LastRefusal { get; }

    void NoteRefusal(string reason);

    /// <summary>Clears <see cref="LastRefusal"/> after a successful contact with the pinned certificate.</summary>
    void NoteAccepted();

    /// <summary>
    /// Records a host that discovery (or a cached LocalService URL) chose. The downgrade
    /// guard and the certificate callback treat this host as LocalService even when it is
    /// not in a private address range (CGNAT, a global IPv6, a hostname).
    /// </summary>
    void RememberHost(string host);

    /// <summary>True when <paramref name="host"/> was recorded by <see cref="RememberHost"/>.</summary>
    bool Remembers(string? host);
}

public static class LocalServiceTrustBanner
{
    /// <summary>
    /// What the Home banner says while a local-service is refused, or null when none is. The reset item exists
    /// only while a certificate is pinned, so only then is it named. Saying it changes no trust.
    /// </summary>
    public static string? RefusalBanner(this ILocalServiceTrust trust) =>
        trust.LastRefusal is not { } refusal ? null
        : trust.IsPinned ? refusal + " Menu > Reset trusted local-service."
        : refusal;
}

public sealed class LocalServiceTrust(ILocalServiceTrustStore store, TimeProvider? time = null) : ILocalServiceTrust
{
    private readonly object _gate = new();
    private LocalServicePin? _pin;
    private bool _loaded;
    private string? _lastRefusal;
    private long _resets;
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public long ResetCount => Interlocked.Read(ref _resets);

    public LocalServicePin? Pin
    {
        get
        {
            lock (_gate)
            {
                return EnsureLoaded();
            }
        }
    }

    public bool IsPinned => Pin is not null;

    public string? LastRefusal
    {
        get
        {
            lock (_gate)
            {
                return _lastRefusal;
            }
        }
    }

    public bool Matches(X509Certificate? certificate)
    {
        var pin = Pin;
        return pin is not null
            && certificate is not null
            && string.Equals(LocalServiceTls.Fingerprint(certificate), pin.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public bool Trust(string sha256, string? instanceId)
    {
        if (!LocalServiceTls.IsFingerprint(sha256))
        {
            throw new ArgumentException("A SHA-256 certificate fingerprint is 64 hex characters.", nameof(sha256));
        }

        lock (_gate)
        {
            if (EnsureLoaded() is not null)
            {
                return false;
            }

            _pin = new LocalServicePin(sha256.ToLowerInvariant(), instanceId, (time ?? TimeProvider.System).GetUtcNow());
            store.Save(_pin);
            _lastRefusal = null;
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _pin = null;
            _loaded = true;
            _lastRefusal = null;
            _hosts.Clear();
            store.Save(null);
            Interlocked.Increment(ref _resets);
        }
    }

    public void NoteRefusal(string reason)
    {
        lock (_gate)
        {
            _lastRefusal = reason;
        }
    }

    public void NoteAccepted()
    {
        lock (_gate)
        {
            _lastRefusal = null;
        }
    }

    public void RememberHost(string host)
    {
        var normalized = LocalServiceTls.NormalizeHost(host);
        if (normalized is null)
        {
            return;
        }

        lock (_gate)
        {
            _hosts.Add(normalized);
        }
    }

    public bool Remembers(string? host)
    {
        var normalized = LocalServiceTls.NormalizeHost(host);
        if (normalized is null)
        {
            return false;
        }

        lock (_gate)
        {
            return _hosts.Contains(normalized);
        }
    }

    private LocalServicePin? EnsureLoaded()
    {
        if (!_loaded)
        {
            _pin = store.Load();
            _loaded = true;
        }

        return _pin;
    }
}

public static class LocalServiceTls
{
    /// <summary>The DNS name in LocalService's self-signed certificate (CN and SAN).</summary>
    public const string CertificateDnsName = "vardy-party-local-service";

    /// <summary>
    /// True where a <see cref="RemoteCertificateValidationCallback"/> breaks the TLS handshake.
    /// On Android 8.1 and 9 (API 27/28) .NET asks the half-built handshake session for its cipher
    /// before calling the callback, gets SSL_NULL_WITH_NULL_NULL, fails validation and the
    /// handshake dies (dotnet/runtime#136456, fixed after .NET 11.0). There LocalService is
    /// reached with its pinned certificate as the only custom root and no callback at all.
    /// </summary>
    public static bool UseCallbackFreeTls =>
        OperatingSystem.IsAndroid() && !OperatingSystem.IsAndroidVersionAtLeast(29);

    /// <summary>Reads the certificate (DER) a TLS server presents, without sending any data.</summary>
    public delegate Task<byte[]?> CertificateFetcher(string host, int port, CancellationToken cancellationToken);

    /// <summary>
    /// Platform reader for the certificate, used on <see cref="UseCallbackFreeTls"/> devices where
    /// .NET cannot complete a handshake with an untrusted certificate (Android: javax.net.ssl).
    /// </summary>
    public static CertificateFetcher? PlatformCertificateFetcher { get; set; }

    private static readonly ConcurrentDictionary<string, byte[]> s_certificates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keeps a certificate LocalService presented and returns its SHA-256.</summary>
    public static string RememberCertificate(byte[] der)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(der)).ToLowerInvariant();
        s_certificates[fingerprint] = der;
        return fingerprint;
    }

    /// <summary>
    /// TLS to LocalService with no validation callback: the pinned certificate is the only trusted
    /// root and the name checked is <see cref="CertificateDnsName"/>. Anything else is refused.
    /// </summary>
    public static async Task<SslStream> AuthenticateCallbackFreeAsync(
        Stream inner,
        string host,
        int port,
        string pinSha256,
        CancellationToken cancellationToken,
        string targetHost = CertificateDnsName)
    {
        var der = await PinnedCertificateAsync(host, port, pinSha256, cancellationToken).ConfigureAwait(false);
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(der));
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                CertificateChainPolicy = policy
            }, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<byte[]> PinnedCertificateAsync(string host, int port, string pinSha256, CancellationToken cancellationToken)
    {
        if (s_certificates.TryGetValue(pinSha256, out var known))
        {
            return known;
        }

        var fetcher = PlatformCertificateFetcher
            ?? throw new AuthenticationException("This device cannot read the local-service certificate.");
        var der = await fetcher(host, port, cancellationToken).ConfigureAwait(false);
        if (der is not { Length: > 0 })
        {
            throw new AuthenticationException("The local-service presented no certificate.");
        }

        if (!string.Equals(RememberCertificate(der), pinSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new AuthenticationException(
                "The local-service certificate is not the one this device trusts. Reset trust in settings if you reinstalled it.");
        }

        return der;
    }

    /// <summary>Stand-in for a pin file that exists but cannot be read: matches no certificate.</summary>
    public const string UnreadablePin = "unreadable";

    public const string DowngradeMessage =
        "Refusing to talk to the local-service over plain HTTP. This client only uses HTTPS.";

    public const string HttpOnlyMessage =
        "This local-service only offers HTTP; update it. This client never talks to it over plain HTTP.";

    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();

    public static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// True for an address literal on this machine or a private / local network: loopback,
    /// RFC 1918, CGNAT/Tailscale (100.64/10), IPv4 and IPv6 link-local, and IPv6 unique-local.
    /// Global IPv6 and hostnames are not included; those are LocalService only when
    /// <see cref="IsLocalService"/> finds them on <see cref="ILocalServiceTrust"/>.
    /// </summary>
    public static bool IsLanHost(string? host)
    {
        if (!IPAddress.TryParse(NormalizeHost(host), out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        return ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

    public static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        return host.Trim().TrimStart('[').TrimEnd(']');
    }

    /// <summary>
    /// True when this request is aimed at the LocalService this device talks to: a host
    /// discovery recorded, or a private / local address literal (including CGNAT).
    /// </summary>
    public static bool IsLocalService(ILocalServiceTrust trust, string? host) =>
        trust.Remembers(host) || IsLanHost(host);

    /// <summary>
    /// Certificate validation for HTTP clients that may reach LocalService. A connection to a LAN
    /// address literal is accepted only for the pinned certificate (never by chain: it is
    /// self-signed). Everything else, and any connection whose host is unknown, uses
    /// <paramref name="fallback"/> or the default result, so a LocalService whose host cannot
    /// be identified is refused rather than trusted.
    /// </summary>
    public static RemoteCertificateValidationCallback ValidationCallback(
        ILocalServiceTrust trust,
        RemoteCertificateValidationCallback? fallback = null) =>
        (sender, certificate, chain, errors) =>
        {
            var host = sender switch
            {
                SslStream stream => stream.TargetHostName,
                HttpRequestMessage request => request.RequestUri?.Host,
                _ => null
            };
            if (IsLocalService(trust, host))
            {
                var ok = trust.Matches(certificate);
                if (!ok)
                {
                    trust.NoteRefusal(trust.IsPinned
                        ? "The local-service certificate is not the one this device trusts. Reset trust in settings if you reinstalled it."
                        : "The local-service certificate is not trusted yet.");
                }

                return ok;
            }

            return fallback?.Invoke(sender, certificate, chain, errors) ?? errors == SslPolicyErrors.None;
        };

    /// <summary>
    /// A TLS handshake to <paramref name="host"/>:<paramref name="port"/> that sends no
    /// application bytes and returns the SHA-256 of the certificate the server presented
    /// (no credential is involved, so it is safe to run before trust exists).
    /// </summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    public static Task<string?> ProbeCertificateAsync(string host, int port, CancellationToken cancellationToken) =>
        ProbeCertificateAsync(host, port, onFailure: null, cancellationToken);

    /// <summary>
    /// <see cref="ProbeCertificateAsync(string, int, CancellationToken)"/> that also reports why a
    /// handshake failed, so a device that cannot reach LocalService over HTTPS logs the cause.
    /// </summary>
    public static async Task<string?> ProbeCertificateAsync(
        string host,
        int port,
        Action<Exception>? onFailure,
        CancellationToken cancellationToken)
    {
        string? presented = null;
        var sawCertificate = false;
        // A peer that accepts TCP but never answers the ClientHello must not stall discovery.
        var caller = cancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(ProbeTimeout);
        cancellationToken = timeout.Token;
        try
        {
            if (UseCallbackFreeTls && PlatformCertificateFetcher is { } fetcher)
            {
                var der = await fetcher(host, port, cancellationToken).ConfigureAwait(false);
                return der is { Length: > 0 } ? RememberCertificate(der) : null;
            }

            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            await using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    sawCertificate = true;
                    presented = certificate is null ? null : Fingerprint(certificate);
                    return presented is not null;
                }
            }, cancellationToken).ConfigureAwait(false);
            return presented ?? (ssl.RemoteCertificate is { } remote ? Fingerprint(remote) : null);
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException
                                       or OperationCanceledException or InvalidOperationException
                                       or PlatformNotSupportedException or CryptographicException)
        {
            onFailure?.Invoke(sawCertificate && presented is null
                ? new System.Security.Authentication.AuthenticationException("LocalService presented no certificate.", ex)
                : ex);
            return null;
        }
    }
}

/// <summary>
/// Thrown before anything is sent when a request would put credentials on plain HTTP to a
/// LocalService this device already trusts over HTTPS.
/// </summary>
public sealed class LocalServiceDowngradeException(string message) : HttpRequestException(message);

/// <summary>
/// Outermost handler for clients that reach LocalService: it never sends to a LocalService
/// address over plain HTTP, pinned or not, whatever the caller built.
/// </summary>
public sealed class LocalServiceTlsGuardHandler(ILocalServiceTrust trust) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { Scheme: "http" } uri
            && LocalServiceTls.IsLocalService(trust, uri.Host))
        {
            trust.NoteRefusal(LocalServiceTls.DowngradeMessage);
            throw new LocalServiceDowngradeException(LocalServiceTls.DowngradeMessage);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
