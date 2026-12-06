using System.Net;
using System.Net.Security;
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
}

public sealed class LocalServiceTrust(ILocalServiceTrustStore store, TimeProvider? time = null) : ILocalServiceTrust
{
    private readonly object _gate = new();
    private LocalServicePin? _pin;
    private bool _loaded;
    private string? _lastRefusal;
    private long _resets;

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
    /// <summary>Stand-in for a pin file that exists but cannot be read: matches no certificate.</summary>
    public const string UnreadablePin = "unreadable";

    public const string DowngradeMessage =
        "Refusing to talk to the local-service over plain HTTP: this device trusts its HTTPS certificate.";

    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();

    public static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// True for an address literal on this machine or a private network (loopback, RFC 1918,
    /// link-local, IPv6 unique-local). LocalService is only ever found by IP on the LAN, so this
    /// separates it from internet hosts that get normal certificate validation.
    /// </summary>
    public static bool IsLanHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || !IPAddress.TryParse(host.Trim('[', ']'), out var ip))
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
                || (b[0] == 169 && b[1] == 254);
        }

        return ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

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
            if (IsLanHost(host))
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

    public static async Task<string?> ProbeCertificateAsync(string host, int port, CancellationToken cancellationToken)
    {
        string? presented = null;
        // A peer that accepts TCP but never answers the ClientHello must not stall discovery.
        var caller = cancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(ProbeTimeout);
        cancellationToken = timeout.Token;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            await using var ssl = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            {
                presented = certificate is null ? null : Fingerprint(certificate);
                return presented is not null;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);
            return presented;
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException
                                       or OperationCanceledException or InvalidOperationException)
        {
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
/// Outermost handler for clients that reach LocalService: once this device has a pin it
/// never sends to a LAN address over plain HTTP, whatever the caller built.
/// </summary>
public sealed class LocalServiceTlsGuardHandler(ILocalServiceTrust trust) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (trust.IsPinned
            && request.RequestUri is { Scheme: "http" } uri
            && LocalServiceTls.IsLanHost(uri.Host))
        {
            trust.NoteRefusal(LocalServiceTls.DowngradeMessage);
            throw new LocalServiceDowngradeException(LocalServiceTls.DowngradeMessage);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
