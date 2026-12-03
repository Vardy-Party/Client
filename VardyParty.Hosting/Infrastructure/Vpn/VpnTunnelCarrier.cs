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
    bool IsConnected { get; }

    bool Serves(string listenHost, int listenPort, string tunnelToken);

    Task StartAsync(VpnCarrierRequest request, CancellationToken cancellationToken);

    Task StopAsync();
}

/// <summary>
/// One outstanding send on a <see cref="ClientWebSocket"/>. Text, binary, and
/// the close frame share it.
/// </summary>
internal sealed class VpnSocketSendGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task RunAsync(Func<Task> send, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await send().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

/// <summary>
/// Holds the websocket the local-service uses for CONNECT. Each open is carried
/// to the exit device, which is the only place the Mullvad tunnel runs.
/// </summary>
public sealed class VpnTunnelCarrier : IVpnCarrierHost
{
    private readonly object _lifecycle = new();
    private CancellationTokenSource? _run;
    private Task? _task;
    private VpnCarrierRequest? _request;
    private bool _connected;

    public bool IsConnected
    {
        get
        {
            lock (_lifecycle)
            {
                return _connected && _run is not null && !_run.IsCancellationRequested;
            }
        }
    }

    public bool Serves(string listenHost, int listenPort, string tunnelToken)
    {
        lock (_lifecycle)
        {
            return _request is { } current
                && string.Equals(current.ListenHost, listenHost, StringComparison.Ordinal)
                && current.ListenPort == listenPort
                && string.Equals(current.TunnelToken, tunnelToken, StringComparison.Ordinal);
        }
    }

    public async Task StartAsync(VpnCarrierRequest request, CancellationToken cancellationToken)
    {
        Task? replaced;
        lock (_lifecycle)
        {
            if (ConnectedUnsynchronized(request))
            {
                return;
            }

            replaced = DetachUnsynchronized();
        }

        await AwaitStopped(replaced).ConfigureAwait(false);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_lifecycle)
        {
            _request = request;
            _run = run;
            _task = RunAsync(request, run.Token, connected);
        }

        try
        {
            await connected.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        Task? task;
        lock (_lifecycle)
        {
            task = DetachUnsynchronized();
        }

        await AwaitStopped(task).ConfigureAwait(false);
    }

    private bool ConnectedUnsynchronized(VpnCarrierRequest request) =>
        _connected
        && _run is not null
        && !_run.IsCancellationRequested
        && _request is not null
        && string.Equals(_request.ListenHost, request.ListenHost, StringComparison.Ordinal)
        && _request.ListenPort == request.ListenPort
        && string.Equals(_request.TunnelToken, request.TunnelToken, StringComparison.Ordinal);

    private Task? DetachUnsynchronized()
    {
        var run = _run;
        var task = _task;
        _run = null;
        _task = null;
        _connected = false;
        _request = null;
        if (run is not null)
        {
            run.Cancel();
            run.Dispose();
        }

        return task;
    }

    private static async Task AwaitStopped(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or SocketException)
        {
            // The tunnel closed.
        }
    }

    private async Task RunAsync(VpnCarrierRequest request, CancellationToken cancellationToken, TaskCompletionSource connected)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + request.AccessToken);
        socket.Options.SetRequestHeader(LocalServiceConnection.HeaderName, request.ConnectionId);
        socket.Options.SetRequestHeader(VpnProtocol.TunnelTokenHeader, request.TunnelToken);
        using var send = new VpnSocketSendGate();
        var links = new Dictionary<int, TcpClient>();
        var copies = new List<Task>();
        try
        {
            await socket.ConnectAsync(request.TunnelUri, cancellationToken).ConfigureAwait(false);
            lock (_lifecycle)
            {
                _connected = true;
            }

            connected.TrySetResult();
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
                    await HandleTextAsync(socket, send, request, links, copies, Encoding.UTF8.GetString(bytes), cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (VpnRelayFrames.TryDecodeData(bytes, out var streamId, out var payload)
                         && links.TryGetValue(streamId, out var client))
                {
                    await client.GetStream().WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            connected.TrySetException(ex);
        }
        finally
        {
            lock (_lifecycle)
            {
                _connected = false;
            }

            foreach (var client in links.Values)
            {
                client.Dispose();
            }

            try
            {
                await Task.WhenAll(copies).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                // The copies end when the socket closes.
            }
        }
    }

    private static async Task HandleTextAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        VpnCarrierRequest request,
        Dictionary<int, TcpClient> links,
        List<Task> copies,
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
            await SendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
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
                await SendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
                return;
            }

            links[id] = client;
            await SendTextAsync(socket, send, new { t = "opened", id }, cancellationToken).ConfigureAwait(false);
            copies.Add(CopyToSocketAsync(socket, send, id, stream, cancellationToken));
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            client.Dispose();
            await SendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CopyToSocketAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        int id,
        NetworkStream stream,
        CancellationToken cancellationToken)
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
                await send.RunAsync(
                    () => socket.SendAsync(frame, WebSocketMessageType.Binary, true, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException)
        {
            // The exit or the local-service closed this stream.
        }

        try
        {
            await SendTextAsync(socket, send, new { t = "close", id }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The websocket is already gone.
        }
    }

    private static Task SendTextAsync(ClientWebSocket socket, VpnSocketSendGate send, object payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        return send.RunAsync(
            () => socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken),
            cancellationToken);
    }
}
