using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// The built LocalService binary as a conformance host: its own ports, data directory and
/// discovery port, the mock Identity Provider's JWKS, and the mock address echo as its egress
/// probe. Never the installed service: no shared ports, no service host, no firewall rules.
/// </summary>
public sealed class LocalServiceProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _log = new();

    private LocalServiceProcess(Process process, int httpPort, int httpsPort, int discoveryPort, IPAddress host, string dataDirectory)
    {
        _process = process;
        HttpPort = httpPort;
        HttpsPort = httpsPort;
        DiscoveryPort = discoveryPort;
        Host = host;
        DataDirectory = dataDirectory;
    }

    public int HttpPort { get; }

    public int HttpsPort { get; }

    public int DiscoveryPort { get; }

    /// <summary>Address clients use: the LAN address when allowed, else loopback.</summary>
    public IPAddress Host { get; }

    public string DataDirectory { get; }

    public string CertSha256 { get; private set; } = "";

    public string Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    /// <summary>
    /// Why binary scenarios cannot run here (no LocalService build found), or null. With
    /// CONFORMANCE_REQUIRED=1 a missing binary fails the run instead (use that where the
    /// sibling M3U8 checkout is built, so a broken checkout cannot pass as skipped).
    /// </summary>
    public static string? MissingBinaryReason()
    {
        try
        {
            var dll = LocateBinary();
            return File.Exists(dll) ? null : "LocalService binary not found at " + dll;
        }
        catch (FileNotFoundException e) when (Environment.GetEnvironmentVariable("CONFORMANCE_REQUIRED") != "1")
        {
            return e.Message;
        }
    }

    public static string LocateBinary()
    {
        var configured = Environment.GetEnvironmentVariable("VARDY_LOCALSERVICE_DLL");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        // Sibling checkout: <repos>/VardyParty-Client and <repos>/M3U8-resolver (or m3u8 on the box mirror).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir?.Parent is { } repos)
        {
            foreach (var name in new[] { "M3U8-resolver", "m3u8" })
            {
                foreach (var config in new[] { "Debug", "Release" })
                {
                    var candidate = Path.Combine(repos.FullName, name, "VardyParty.LocalService", "bin", config, "net11.0", "VardyParty.LocalService.dll");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        throw new FileNotFoundException("LocalService binary not found; build M3U8-resolver or set VARDY_LOCALSERVICE_DLL.");
    }

    public static async Task<LocalServiceProcess> StartAsync(MockIdentityProvider idp, int hostEchoPort, bool bindLan, string? httpEnabled = null)
    {
        var dll = LocateBinary();
        var data = Path.Combine(Path.GetTempPath(), "vardy-conformance", "ls-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(data);
        var http = Net.FreeTcpPort();
        var https = Net.FreeTcpPort();
        var udp = Net.FreeUdpPort();
        var host = bindLan && Net.LanAddress is { } lan ? lan : IPAddress.Loopback;
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(dll)!
        };
        foreach (var a in new[]
                 {
                     dll,
                     "--Conformance:Enabled=true",
                     $"--Conformance:HttpPort={http}",
                     $"--Conformance:HttpsPort={https}",
                     $"--Conformance:DiscoveryPort={udp}",
                     $"--Conformance:BindAddress={(host.Equals(IPAddress.Loopback) ? "loopback" : "any")}",
                     $"--Conformance:DataDirectory={data}",
                     $"--Auth0:Domain={MockIdentityProvider.Domain}",
                     $"--Auth0:Audience={MockIdentityProvider.Audience}",
                     $"--Auth0:OfflineJwksPath={idp.JwksPath}",
                     $"--Vpn:SelfTestProbeUrl=http://localhost:{hostEchoPort}/json",
                     $"--Tls:HttpEnabled={httpEnabled ?? "true"}",
                     "--Logging:LogLevel:Default=Information",
                 })
        {
            psi.ArgumentList.Add(a);
        }

        // Never inherit a developer's local-service settings or bypasses.
        psi.Environment.Remove("VARDYPARTY_LOOPBACK_AUTH_BYPASS");
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        var process = Process.Start(psi)!;
        var ls = new LocalServiceProcess(process, http, https, udp, host, data);
        process.OutputDataReceived += (_, e) => ls.Append(e.Data);
        process.ErrorDataReceived += (_, e) => ls.Append(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await ls.WaitHealthyAsync();
        return ls;
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_log)
        {
            _log.AppendLine(line);
        }
    }

    private async Task WaitHealthyAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException("LocalService exited during start:\n" + Log);
            }

            try
            {
                var text = await client.GetStringAsync($"http://127.0.0.1:{HttpPort}/health");
                using var doc = JsonDocument.Parse(text);
                CertSha256 = doc.RootElement.GetProperty("certSha256").GetString()!;
                return;
            }
            catch (Exception)
            {
                await Task.Delay(200);
            }
        }

        throw new TimeoutException("LocalService did not become healthy:\n" + Log);
    }

    /// <summary>A real discovery exchange with the binary: probe its UDP port, return the reply text.</summary>
    public async Task<string> DiscoveryReplyAsync()
    {
        using var udp = new UdpClient(new IPEndPoint(Host.Equals(IPAddress.Loopback) ? IPAddress.Loopback : IPAddress.Any, 0));
        var probe = Encoding.UTF8.GetBytes("""{"type":"vardy-party-discovery","version":1}""");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await udp.SendAsync(probe, probe.Length, new IPEndPoint(Host, DiscoveryPort));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                var r = await udp.ReceiveAsync(cts.Token);
                return Encoding.UTF8.GetString(r.Buffer);
            }
            catch (OperationCanceledException)
            {
            }
        }

        throw new TimeoutException("no discovery reply");
    }

    /// <summary>The discovery reply re-pointed (as an intermediary would) at another port, optionally tampered.</summary>
    public static string Rewrite(string reply, Action<JsonObject> change)
    {
        var node = JsonNode.Parse(reply)!.AsObject();
        change(node);
        return node.ToJsonString();
    }

    /// <summary>
    /// An HTTPS client pinned to this Server's certificate, for the harness's own reads and
    /// for scripted parties (e.g. a claim holder that never attaches).
    /// </summary>
    public HttpClient PinnedClient(string? bearer, string? connection = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && string.Equals(
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cert.GetRawCertData())),
                        CertSha256,
                        StringComparison.OrdinalIgnoreCase)
            }
        };
        var client = new HttpClient(handler) { BaseAddress = new Uri($"https://{Host}:{HttpsPort}"), Timeout = TimeSpan.FromSeconds(30) };
        if (bearer is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vardy-Connection", connection ?? "harness-" + Guid.NewGuid().ToString("N")[..8]);
        return client;
    }

    public async Task<JsonObject> VpnStatusAsync(string bearer)
    {
        using var client = PinnedClient(bearer, "harness-reader");
        var text = await client.GetStringAsync("/vpn");
        return JsonNode.Parse(text)!.AsObject();
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        try
        {
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
        }

        _process.Dispose();
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
