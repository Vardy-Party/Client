using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>Scripted protocol parties driven straight from the harness (raw HTTP over the pinned TLS).</summary>
public static class Scripted
{
    /// <summary>A local-network literal for claims whose holder never listens (placeholder, never dialled).</summary>
    public const string ParkedListenHost = "192.168.77.20";

    public static async Task<(int Status, string Body)> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, string? tunnelToken = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (tunnelToken is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Vardy-Tunnel-Token", tunnelToken);
        }

        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A claim that is enabled but never attaches a carrier (not live).</summary>
    public static async Task<string> ParkClaimAsync(Rig rig, string connection = "scripted-holder")
    {
        using var client = rig.Server.PinnedClient(rig.Bearer, connection);
        var put = await SendAsync(client, HttpMethod.Put, "/vpn/profile?takeover=true", new { conf = Rig.SampleConf() });
        Assert.Equal(200, put.Status);
        var enable = await SendAsync(client, HttpMethod.Post, "/vpn/enable", new { listenHost = ParkedListenHost, listenPort = 48732, takeover = true });
        Assert.True(enable.Status == 200, "park enable: " + enable.Body);
        return JsonNode.Parse(enable.Body)!["tunnelToken"]!.GetValue<string>();
    }

    public static string PlayPath(string page = "http://origin.example.invalid/live") => "/play/" + Uri.EscapeDataString(page);

    /// <summary>Opens a carrier socket with the given bearer and connection id; returns the close status or "open".</summary>
    public static async Task<string> TryOpenCarrierAsync(LocalServiceProcess server, string? bearer, string connection, string? tunnelToken = null)
    {
        using var ws = new ClientWebSocket();
        if (bearer is not null)
        {
            ws.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
        }

        ws.Options.SetRequestHeader("X-Vardy-Connection", connection);
        if (tunnelToken is not null)
        {
            ws.Options.SetRequestHeader("X-Vardy-Tunnel-Token", tunnelToken);
        }

        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            cert is not null && string.Equals(Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())), server.CertSha256, StringComparison.OrdinalIgnoreCase);
        ws.Options.CollectHttpResponseDetails = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri($"wss://{server.Host}:{server.HttpsPort}/vpn/tunnel"), cts.Token);
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            return "open";
        }
        catch (WebSocketException)
        {
            return ((int)ws.HttpStatusCode).ToString();
        }
    }

    /// <summary>A raw HTTP/1.1 request over a plain socket, optionally from a chosen local address.</summary>
    public static async Task<(int Status, string Text)> RawHttpAsync(IPAddress to, int port, string request, IPAddress? from = null)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        if (from is not null)
        {
            client.Client.Bind(new IPEndPoint(from, 0));
        }

        await client.ConnectAsync(to, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[8192];
        var text = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
            {
                text.Append(Encoding.ASCII.GetString(buffer, 0, n));
                if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
        }

        var all = text.ToString();
        var status = all.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) && int.TryParse(all.AsSpan(9, 3), out var s) ? s : 0;
        return (status, all);
    }

    public static string Request(string method, string path, string host, string? bearer, string body = "") =>
        $"{method} {path} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\nX-Vardy-Connection: raw-peer\r\n"
        + (bearer is null ? "" : $"Authorization: Bearer {bearer}\r\n")
        + (body.Length > 0 ? $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}" : "Content-Length: 0\r\n\r\n");
}
