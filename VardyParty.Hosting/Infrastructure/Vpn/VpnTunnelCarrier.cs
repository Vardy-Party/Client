using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VardyParty.Ports;

namespace VardyParty.Hosting;

public sealed record VpnCarrierRequest(
    Uri TunnelUri,
    string AccessToken,
    string ConnectionId,
    string ListenHost,
    int ListenPort,
    string TunnelToken);

public interface IVpnCarrierHost
{
    Task StartAsync(VpnCarrierRequest request, CancellationToken cancellationToken);

    Task StopAsync();
}

/// <summary>
/// Holds the websocket the local-service uses for CONNECT. Each open is carried
/// to the exit device, which is the only place the Mullvad tunnel runs.
/// </summary>
public sealed class VpnTunnelCarrier : IVpnCarrierHost
{
    private CancellationTokenSource? _run;
    private Task? _task;

    public Task StartAsync(VpnCarrierRequest request, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        _run?.Cancel();
        var run = new CancellationTokenSource();
        _run = run;
        _task = RunAsync(request, run.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var run = _run;
        _run = null;
        if (run is not null)
        {
            run.Cancel();
            run.Dispose();
        }

        var task = _task;
        _task = null;
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
                // The tunnel closed.
            }
        }
    }

    internal static async Task RunAsync(VpnCarrierRequest request, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + request.AccessToken);
        socket.Options.SetRequestHeader(LocalServiceConnection.HeaderName, request.ConnectionId);
        await socket.ConnectAsync(request.TunnelUri, cancellationToken).ConfigureAwait(false);
        var links = new Dictionary<int, TcpClient>();
        try
        {
            var buffer = new byte[VpnRelayFrames.MaxPayload + 64];
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var bytes = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    await HandleTextAsync(socket, request, links, Encoding.UTF8.GetString(bytes), cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (VpnRelayFrames.TryDecodeData(bytes, out var streamId, out var payload)
                         && links.TryGetValue(streamId, out var client))
                {
                    await client.GetStream().WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            foreach (var client in links.Values)
            {
                client.Dispose();
            }
        }
    }

    private static async Task HandleTextAsync(
        ClientWebSocket socket,
        VpnCarrierRequest request,
        Dictionary<int, TcpClient> links,
        string json,
        CancellationToken cancellationToken)
    {
        JsonElement frame;
        try
        {
            using var doc = JsonDocument.Parse(json);
            frame = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        if (!frame.TryGetProperty("t", out var kind) || !frame.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id))
        {
            return;
        }

        var name = kind.GetString();
        if (name == "close")
        {
            if (links.Remove(id, out var closed))
            {
                closed.Dispose();
            }

            return;
        }

        if (name != "open")
        {
            return;
        }

        var host = frame.TryGetProperty("host", out var hostEl) ? hostEl.GetString() : null;
        var port = frame.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var parsed) ? parsed : 0;
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            await SendTextAsync(socket, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(request.ListenHost, request.ListenPort, cancellationToken).ConfigureAwait(false);
            var stream = client.GetStream();
            var connect = Encoding.ASCII.GetBytes(
                "CONNECT " + host + ":" + port + " HTTP/1.1\r\nHost: " + host + ":" + port
                + "\r\nProxy-Authorization: Bearer " + request.TunnelToken + "\r\n\r\n");
            await stream.WriteAsync(connect, cancellationToken).ConfigureAwait(false);
            var header = new byte[512];
            var read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
            var text = Encoding.ASCII.GetString(header, 0, read);
            if (!text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && !text.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
            {
                client.Dispose();
                await SendTextAsync(socket, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
                return;
            }

            links[id] = client;
            await SendTextAsync(socket, new { t = "opened", id }, cancellationToken).ConfigureAwait(false);
            _ = CopyToSocketAsync(socket, id, stream, cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            client.Dispose();
            await SendTextAsync(socket, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CopyToSocketAsync(ClientWebSocket socket, int id, NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[VpnRelayFrames.MaxPayload];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var frame = VpnRelayFrames.EncodeData(id, buffer.AsSpan(0, read));
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException)
        {
            // The exit or the local-service closed this stream.
        }

        try
        {
            await SendTextAsync(socket, new { t = "close", id }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // The websocket is already gone.
        }
    }

    private static Task SendTextAsync(ClientWebSocket socket, object payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
    }
}
