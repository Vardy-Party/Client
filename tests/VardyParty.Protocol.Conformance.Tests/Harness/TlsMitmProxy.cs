using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// A TLS man-in-the-middle: terminates the Client's TLS with its own certificate and opens
/// its own TLS to the real Server (pinned to the Server's certificate). It records every
/// decrypted request head in order. Used two ways: as an attacker (the Client must refuse
/// it, so it records nothing), and, when a scenario deliberately trusts it, as a recording
/// proxy that checks message order and headers against the spec.
/// </summary>
public sealed class TlsMitmProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _target;
    private readonly string _targetSha;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private int _handshakes;
    private int _failedHandshakes;

    public TlsMitmProxy(IPAddress listen, IPEndPoint target, string targetSha256)
    {
        _target = target;
        _targetSha = targetSha256;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=mitm.example.invalid", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _certificate = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
        Sha256 = Convert.ToHexString(SHA256.HashData(_certificate.RawData)).ToLowerInvariant();
        _listener = new TcpListener(listen, 0);
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>This proxy's own certificate fingerprint (what a spoofed announcement would carry).</summary>
    public string Sha256 { get; }

    public int Handshakes => Volatile.Read(ref _handshakes);

    public int FailedHandshakes => Volatile.Read(ref _failedHandshakes);

    /// <summary>Decrypted request heads (request line + headers) in arrival order.</summary>
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient c;
            try
            {
                c = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(c));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            using var inbound = new SslStream(client.GetStream(), false);
            try
            {
                await inbound.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, _stop.Token);
                Interlocked.Increment(ref _handshakes);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _failedHandshakes);
                return;
            }

            using var server = new TcpClient();
            await server.ConnectAsync(_target);
            using var outbound = new SslStream(server.GetStream(), false, (_, cert, _, _) =>
                cert is not null && string.Equals(Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())), _targetSha, StringComparison.OrdinalIgnoreCase));
            await outbound.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localservice" }, _stop.Token);
            var up = PumpRecordingAsync(inbound, outbound);
            var down = PumpAsync(outbound, inbound);
            await Task.WhenAny(up, down);
        }
    }

    private async Task PumpRecordingAsync(Stream from, Stream to)
    {
        var buffer = new byte[16 * 1024];
        var parser = new RequestStreamParser(Requests.Enqueue);
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer, _stop.Token);
                if (n == 0)
                {
                    return;
                }

                parser.Feed(buffer.AsSpan(0, n));
                await to.WriteAsync(buffer.AsMemory(0, n), _stop.Token);
                await to.FlushAsync(_stop.Token);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// HTTP/1.1 request framing on one connection: heads are recorded; bodies are skipped by
    /// Content-Length or chunked encoding; after an Upgrade the rest is opaque.
    /// </summary>
    public sealed class RequestStreamParser(Action<RecordedRequest> onRequest)
    {
        private readonly List<byte> _pending = [];
        private long _bodyRemaining;
        private bool _chunked;
        private bool _upgraded;
        private bool _inTrailer;

        public void Feed(ReadOnlySpan<byte> data)
        {
            if (_upgraded)
            {
                return;
            }

            _pending.AddRange(data.ToArray());
            while (Step())
            {
            }
        }

        private bool Step()
        {
            if (_upgraded)
            {
                _pending.Clear();
                return false;
            }

            if (_bodyRemaining > 0)
            {
                var take = (int)Math.Min(_bodyRemaining, _pending.Count);
                _pending.RemoveRange(0, take);
                _bodyRemaining -= take;
                if (_bodyRemaining > 0)
                {
                    return false;
                }

                if (_chunked)
                {
                    _bodyRemaining = -2; // CRLF after the chunk data
                }

                return true;
            }

            if (_bodyRemaining == -2)
            {
                if (_pending.Count < 2)
                {
                    return false;
                }

                _pending.RemoveRange(0, 2);
                _bodyRemaining = 0;
                return true;
            }

            if (_chunked)
            {
                var line = ReadLine();
                if (line is null)
                {
                    return false;
                }

                if (_inTrailer)
                {
                    if (line.Length == 0)
                    {
                        _chunked = false;
                        _inTrailer = false;
                    }

                    return true;
                }

                var size = Convert.ToInt64(line.Split(';')[0].Trim(), 16);
                if (size == 0)
                {
                    _inTrailer = true;
                }
                else
                {
                    _bodyRemaining = size;
                }

                return true;
            }

            var headEnd = IndexOfHeadEnd();
            if (headEnd < 0)
            {
                return false;
            }

            var head = Encoding.ASCII.GetString(_pending.GetRange(0, headEnd).ToArray());
            _pending.RemoveRange(0, headEnd + 4);
            var request = RecordedRequest.Parse(head);
            onRequest(request);
            if (request.Header("Upgrade") is not null)
            {
                _upgraded = true;
                return true;
            }

            if ((request.Header("Transfer-Encoding") ?? "").Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                _chunked = true;
            }
            else if (long.TryParse(request.Header("Content-Length"), out var length) && length > 0)
            {
                _bodyRemaining = length;
            }

            return true;
        }

        private string? ReadLine()
        {
            for (var i = 0; i + 1 < _pending.Count; i++)
            {
                if (_pending[i] == '\r' && _pending[i + 1] == '\n')
                {
                    var line = Encoding.ASCII.GetString(_pending.GetRange(0, i).ToArray());
                    _pending.RemoveRange(0, i + 2);
                    return line;
                }
            }

            return null;
        }

        private int IndexOfHeadEnd()
        {
            for (var i = 0; i + 3 < _pending.Count; i++)
            {
                if (_pending[i] == '\r' && _pending[i + 1] == '\n' && _pending[i + 2] == '\r' && _pending[i + 3] == '\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private async Task PumpAsync(Stream from, Stream to)
    {
        try
        {
            await from.CopyToAsync(to, _stop.Token);
        }
        catch (Exception)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed record RecordedRequest(string Method, string Path, IReadOnlyList<KeyValuePair<string, string>> Headers)
{
    public string? Header(string name) =>
        Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    public static RecordedRequest Parse(string head)
    {
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        var headers = lines.Skip(1)
            .Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2)
            .Select(p => new KeyValuePair<string, string>(p[0].Trim(), p[1].Trim()))
            .ToList();
        return new RecordedRequest(first[0], first.Length > 1 ? first[1] : "", headers);
    }

    public override string ToString() => Method + " " + Path;
}
