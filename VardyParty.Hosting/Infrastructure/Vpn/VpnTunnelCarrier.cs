using System.Collections.Concurrent;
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
    string TunnelToken,
    string? ExitCertSha256 = null,
    Func<CancellationToken, Task<string?>>? AccessTokenProvider = null,
    string? LocalServicePinSha256 = null);

public interface IVpnCarrierHost
{
    bool IsConnected { get; }

    bool Serves(string listenHost, int listenPort, string? exitCertSha256);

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
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(15);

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

    public bool Serves(string listenHost, int listenPort, string? exitCertSha256)
    {
        lock (_lifecycle)
        {
            return _request is { } current
                && string.Equals(current.ListenHost, listenHost, StringComparison.Ordinal)
                && current.ListenPort == listenPort
                && !string.IsNullOrWhiteSpace(exitCertSha256)
                && string.Equals(current.ExitCertSha256, exitCertSha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    public async Task StartAsync(VpnCarrierRequest request, CancellationToken cancellationToken)
    {
        // The access token goes in the upgrade request: never over cleartext to a LocalService
        // this device trusts over HTTPS.
        if (!string.IsNullOrWhiteSpace(request.LocalServicePinSha256)
            && !string.Equals(request.TunnelUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalServiceDowngradeException(LocalServiceTls.DowngradeMessage);
        }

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
        && string.Equals(_request.TunnelToken, request.TunnelToken, StringComparison.Ordinal)
        && string.Equals(_request.ExitCertSha256, request.ExitCertSha256, StringComparison.OrdinalIgnoreCase);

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

    internal static void ConfigureSocket(ClientWebSocket socket, VpnCarrierRequest request)
    {
        socket.Options.KeepAliveInterval = KeepAliveInterval;
        socket.Options.KeepAliveTimeout = KeepAliveTimeout;
        if (request.TunnelUri.Scheme == "wss" && !string.IsNullOrWhiteSpace(request.LocalServicePinSha256))
        {
            // LocalService's certificate is self-signed: accept exactly the pinned one, nothing else.
            var pin = request.LocalServicePinSha256;
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null
                && string.Equals(LocalServiceTls.Fingerprint(certificate), pin, StringComparison.OrdinalIgnoreCase);
        }

        socket.Options.SetRequestHeader("Authorization", "Bearer " + request.AccessToken);
        socket.Options.SetRequestHeader(LocalServiceConnection.HeaderName, request.ConnectionId);
        if (!string.IsNullOrEmpty(request.TunnelToken))
        {
            socket.Options.SetRequestHeader(VpnProtocol.TunnelTokenHeader, request.TunnelToken);
        }
    }

    private async Task RunAsync(VpnCarrierRequest request, CancellationToken cancellationToken, TaskCompletionSource connected)
    {
        using var socket = new ClientWebSocket();
        ConfigureSocket(socket, request);
        using var send = new VpnSocketSendGate();
        var links = new ConcurrentDictionary<int, Stream>();
        var pendingOpens = new ConcurrentDictionary<int, CancellationTokenSource>();
        var tasks = new ConcurrentDictionary<int, Task>();
        var nextTaskId = 0;
        try
        {
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(ConnectTimeout);
                try
                {
                    await socket.ConnectAsync(request.TunnelUri, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new WebSocketException("VPN carrier connection timed out.", ex);
                }
            }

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
                    DispatchText(
                        socket,
                        send,
                        request,
                        links,
                        pendingOpens,
                        tasks,
                        () => Interlocked.Increment(ref nextTaskId),
                        Encoding.UTF8.GetString(bytes),
                        cancellationToken);
                }
                else if (VpnRelayFrames.TryDecodeData(bytes, out var streamId, out var payload)
                         && links.TryGetValue(streamId, out var stream))
                {
                    try
                    {
                        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                    {
                        CloseLink(streamId, links, pendingOpens);
                        TrySendCloseInBackground(socket, send, streamId);
                    }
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

            foreach (var cts in pendingOpens.Values)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already completed.
                }
            }

            foreach (var stream in links.Values)
            {
                stream.Dispose();
            }

            try
            {
                await Task.WhenAll(tasks.Values).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                // The background stream tasks end when the socket closes.
            }
        }
    }

    private static void DispatchText(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        VpnCarrierRequest request,
        ConcurrentDictionary<int, Stream> links,
        ConcurrentDictionary<int, CancellationTokenSource> pendingOpens,
        ConcurrentDictionary<int, Task> tasks,
        Func<int> allocateTaskId,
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
            CloseLink(id, links, pendingOpens);
            return;
        }

        if (name != "open")
        {
            return;
        }

        var host = frame.TryGetProperty("host", out var hostEl) ? hostEl.GetString() : null;
        var port = frame.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var parsed) ? parsed : 0;
        var taskId = allocateTaskId();
        var task = Task.Run(
            async () =>
            {
                try
                {
                    await OpenAndRelayAsync(socket, send, request, links, pendingOpens, id, host, port, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    tasks.TryRemove(taskId, out _);
                }
            },
            CancellationToken.None);
        tasks[taskId] = task;
    }

    private static async Task OpenAndRelayAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        VpnCarrierRequest request,
        ConcurrentDictionary<int, Stream> links,
        ConcurrentDictionary<int, CancellationTokenSource> pendingOpens,
        int id,
        string? host,
        int port,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            await TrySendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var openCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        openCts.CancelAfter(ConnectTimeout);
        pendingOpens[id] = openCts;

        Stream? stream = null;
        try
        {
            // Resolve per open: the websocket outlives any one access token.
            var bearer = request.AccessTokenProvider is { } provider
                ? await provider(openCts.Token).ConfigureAwait(false)
                : request.AccessToken;
            stream = await HttpConnectTunnel.DialAsync(
                request.ListenHost,
                request.ListenPort,
                host,
                port,
                bearer,
                openCts.Token,
                request.ExitCertSha256).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            pendingOpens.TryRemove(id, out _);
            if (!cancellationToken.IsCancellationRequested)
            {
                await TrySendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (!pendingOpens.TryRemove(id, out _) || openCts.IsCancellationRequested)
        {
            stream.Dispose();
            return;
        }

        links[id] = stream;
        if (!await TrySendTextAsync(socket, send, new { t = "opened", id }, cancellationToken).ConfigureAwait(false))
        {
            CloseLink(id, links, pendingOpens);
            return;
        }

        await CopyToSocketAsync(socket, send, links, id, stream, cancellationToken).ConfigureAwait(false);
    }

    private static void CloseLink(
        int id,
        ConcurrentDictionary<int, Stream> links,
        ConcurrentDictionary<int, CancellationTokenSource> pendingOpens)
    {
        if (pendingOpens.TryRemove(id, out var openCts))
        {
            try
            {
                openCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed.
            }
        }

        if (links.TryRemove(id, out var closed))
        {
            closed.Dispose();
        }
    }

    private static void TrySendCloseInBackground(ClientWebSocket socket, VpnSocketSendGate send, int id) =>
        _ = TrySendTextAsync(socket, send, new { t = "close", id }, CancellationToken.None);

    private static async Task CopyToSocketAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        ConcurrentDictionary<int, Stream> links,
        int id,
        Stream stream,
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
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The exit or the local-service closed this stream.
        }
        finally
        {
            if (links.TryRemove(id, out var removed))
            {
                removed.Dispose();
            }
        }

        await TrySendTextAsync(socket, send, new { t = "close", id }, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<bool> TrySendTextAsync(ClientWebSocket socket, VpnSocketSendGate send, object payload, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            await send.RunAsync(
                () => socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }
}
