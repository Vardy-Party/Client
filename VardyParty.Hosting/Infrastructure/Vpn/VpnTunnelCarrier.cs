using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
    string? LocalServicePinSha256 = null,
    IVpnDialer? LocalExit = null);

public interface IVpnCarrierHost
{
    bool IsConnected { get; }

    /// <summary>
    /// A relay LocalService asked for opened or moved data within <see cref="ExitPeerTracker.Window"/>:
    /// it is fetching through this device's tunnel now. An idle open connection does not count.
    /// </summary>
    bool RelayedRecently => false;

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
public sealed class VpnTunnelCarrier(ILogger<VpnTunnelCarrier>? logger = null) : IVpnCarrierHost
{
    /// <summary>How often (in opens) the per-host relay counts are written to the log.</summary>
    internal const int CountsLogEvery = 25;

    /// <summary>Per-host relay outcomes this carrier carried for LocalService (TV log, Jon 6 Dec 2026).</summary>
    public VpnRelayHostStats RelayStats { get; } = new();

    /// <summary>Dial cap, failed-host backoff and warning rate limit for relays.</summary>
    internal VpnRelayGuard RelayGuard { get; } = new();

    /// <summary>
    /// Shared byte budget for relayed downloads, so a scraper browser cannot take the exit
    /// device's CPU and Wi-Fi from the stream it is playing (TV, 12 Dec 2026).
    /// </summary>
    internal VpnRelayThrottle RelayThrottle { get; init; } = new();

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    internal const int DialAttempts = 2;
    internal static readonly TimeSpan DialRetryDelay = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(15);

    private readonly object _lifecycle = new();
    private CancellationTokenSource? _run;
    private Task? _task;
    private VpnCarrierRequest? _request;
    private bool _connected;
    private long _relayedAtTicks;

    /// <summary>Clock for <see cref="RelayedRecently"/>.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public bool RelayedRecently
    {
        get
        {
            var at = Interlocked.Read(ref _relayedAtTicks);
            return at != 0 && Clock.GetUtcNow().UtcTicks - at <= ExitPeerTracker.Window.Ticks;
        }
    }

    private void NoteRelayActivity() => Interlocked.Exchange(ref _relayedAtTicks, Clock.GetUtcNow().UtcTicks);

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
        // CLI-SEC-02: nor to an unpinned one across the LAN. Plain ws:// is allowed only to
        // loopback (this machine), where nothing crosses the network.
        if (RefusesCleartext(request))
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

    /// <summary>
    /// On devices where a TLS validation callback breaks the handshake, wss to LocalService goes
    /// through a handler that trusts only the pinned certificate as its root (no callback).
    /// </summary>
    internal static HttpMessageInvoker? CallbackFreeInvoker(VpnCarrierRequest request)
    {
        if (request.TunnelUri.Scheme != "wss"
            || string.IsNullOrWhiteSpace(request.LocalServicePinSha256)
            || !LocalServiceTls.UseCallbackFreeTls)
        {
            return null;
        }

        var pin = request.LocalServicePinSha256;
        return new HttpMessageInvoker(
            new LocalServiceCallbackFreeTlsHandler(_ => true, () => pin)
            {
                InnerHandler = LocalServiceCallbackFreeTlsHandler.CreateInner()
            },
            disposeHandler: true);
    }

    private sealed class InvokerLifetime(Func<HttpMessageInvoker?> invoker) : IDisposable
    {
        public void Dispose() => invoker()?.Dispose();
    }

    /// <summary>
    /// True when the upgrade request (Auth0 token, tunnel token) would travel in clear text
    /// over the network: any ws:// to a non-loopback host, or ws:// to a pinned LocalService.
    /// </summary>
    internal static bool RefusesCleartext(VpnCarrierRequest request)
    {
        if (string.Equals(request.TunnelUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(request.LocalServicePinSha256) || !request.TunnelUri.IsLoopback;
    }

    internal static void ConfigureSocket(ClientWebSocket socket, VpnCarrierRequest request)
    {
        socket.Options.KeepAliveInterval = KeepAliveInterval;
        socket.Options.KeepAliveTimeout = KeepAliveTimeout;
        if (request.TunnelUri.Scheme == "wss" && !string.IsNullOrWhiteSpace(request.LocalServicePinSha256)
            && !LocalServiceTls.UseCallbackFreeTls)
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
        HttpMessageInvoker? callbackFreeInvoker = null;
        using var invokerLifetime = new InvokerLifetime(() => callbackFreeInvoker);
        ConfigureSocket(socket, request);
        using var send = new VpnSocketSendGate();
        var links = new ConcurrentDictionary<int, VpnRelayLink>();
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
                    if (CallbackFreeInvoker(request) is { } invoker)
                    {
                        // Owned by the socket's connection for its lifetime; disposed with this run.
                        callbackFreeInvoker = invoker;
                        await socket.ConnectAsync(request.TunnelUri, invoker, connectCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await socket.ConnectAsync(request.TunnelUri, connectCts.Token).ConfigureAwait(false);
                    }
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
                         && links.TryGetValue(streamId, out var link))
                {
                    NoteRelayActivity();
                    if (!link.TryQueue(payload))
                    {
                        logger?.LogWarning("[VpnCarrier] relay {Id} dropped: the exit is not taking its data", streamId);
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

            foreach (var link in links.Values)
            {
                link.Dispose();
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

    private void DispatchText(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        VpnCarrierRequest request,
        ConcurrentDictionary<int, VpnRelayLink> links,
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
            // Data sent before the close is still written.
            CloseLink(id, links, pendingOpens, finishWrites: true);
            return;
        }

        if (name != "open")
        {
            return;
        }

        var host = frame.TryGetProperty("host", out var hostEl) ? hostEl.GetString() : null;
        var port = frame.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out var parsed) ? parsed : 0;
        NoteRelayActivity();
        var taskId = allocateTaskId();
        var task = Task.Run(
            async () =>
            {
                using var work = VardyParty.Kernel.WorkActivity.Begin("relay");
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

    private async Task OpenAndRelayAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        VpnCarrierRequest request,
        ConcurrentDictionary<int, VpnRelayLink> links,
        ConcurrentDictionary<int, CancellationTokenSource> pendingOpens,
        int id,
        string? host,
        int port,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            logger?.LogWarning("[VpnCarrier] relay open refused: bad target {Host}:{Port}", host, port);
            await TrySendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (RelayGuard.IsBackedOff(host))
        {
            // Failed several times in a row: refuse at once for a while rather than dial again.
            RelayStats.Record(host, opened: false);
            logger?.LogDebug("[VpnCarrier] relay {Host}:{Port} refused: backing off after repeated failures", host, port);
            await TrySendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Held for the life of the relay: a page that holds dozens of ad and tracker
        // connections open cannot keep the exit device's threads and TLS state busy.
        using var relaySlot = RelayGuard.TryEnterRelay(host);
        if (relaySlot is null)
        {
            RelayStats.Record(host, opened: false);
            logger?.LogDebug("[VpnCarrier] relay {Host}:{Port} refused: {Max} relays already open", host, port, VpnRelayGuard.MaxActiveRelays);
            await TrySendTextAsync(socket, send, new { t = "open-failed", id }, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Its own source, so a timeout is told apart from a close or a shutdown.
        using var openTimeout = new CancellationTokenSource(ConnectTimeout);
        using var openCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, openTimeout.Token);
        pendingOpens[id] = openCts;
        var dialling = false;

        Stream? stream = null;
        IDisposable? dialSlot = null;
        try
        {
            // Bounded dials: a page that opens dozens of hosts at once queues here (inside its
            // own open timeout) instead of starving the device's CPU.
            dialSlot = await RelayGuard.EnterDialAsync(host, openCts.Token).ConfigureAwait(false);
            // Running out of time while still queued says nothing about the host.
            dialling = true;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (request.LocalExit is { } localExit)
                    {
                        // This device is the exit: dial the tunnel itself. Going out to our own
                        // LAN listener would cost two TLS handshakes and a token check per
                        // connection (TV, 12 Dec 2026). The dialer is the same Mullvad tunnel
                        // the listener uses, so a down tunnel still refuses and never goes direct.
                        stream = await localExit.DialAsync(host, port, openCts.Token).ConfigureAwait(false);
                        break;
                    }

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
                    break;
                }
                catch (Exception ex) when (attempt < DialAttempts
                                           && !openCts.IsCancellationRequested
                                           && ex is not OperationCanceledException)
                {
                    // A quick refusal through the tunnel is often a one-off (a slow lookup in the
                    // tunnel's resolver: statics2.tcpwe138stya.ru, 21:08): try once more inside
                    // the same open timeout before answering open-failed.
                    logger?.LogDebug("[VpnCarrier] relay {Host}:{Port} attempt {Attempt} failed ({Error}); retrying",
                        host, port, attempt, VpnRelayHostStats.Describe(ex));
                    await Task.Delay(DialRetryDelay, openCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            // Any failure (exit refused CONNECT, TLS, timeout...) answers open-failed: an
            // unanswered open would leave LocalService's page waiting with no verdict.
            dialSlot?.Dispose();
            pendingOpens.TryRemove(id, out _);
            if (!cancellationToken.IsCancellationRequested)
            {
                var counts = RelayStats.Record(host, opened: false);
                var level = RelayGuard.RecordFailure(host) ? LogLevel.Warning : LogLevel.Debug;
                logger?.Log(
                    level,
                    "[VpnCarrier] relay {Host}:{Port} failed through the exit: {Error} ({Counts})",
                    host, port, VpnRelayHostStats.Describe(ex), counts);
                LogCountsIfDue();
                var reason = VpnOpenFailure.From(ex, dialling && openTimeout.IsCancellationRequested);
                object answer = reason is null
                    ? new { t = "open-failed", id }
                    : new { t = "open-failed", id, reason };
                await TrySendTextAsync(socket, send, answer, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        dialSlot?.Dispose();
        if (!pendingOpens.TryRemove(id, out _) || openCts.IsCancellationRequested)
        {
            stream.Dispose();
            return;
        }

        links[id] = new VpnRelayLink(stream, () =>
        {
            CloseLink(id, links, pendingOpens);
            TrySendCloseInBackground(socket, send, id);
        });
        RelayStats.Record(host, opened: true);
        RelayGuard.RecordSuccess(host);
        LogCountsIfDue();
        if (!await TrySendTextAsync(socket, send, new { t = "opened", id }, cancellationToken).ConfigureAwait(false))
        {
            CloseLink(id, links, pendingOpens);
            return;
        }

        await CopyToSocketAsync(socket, send, links, id, stream, RelayThrottle, NoteRelayActivity, cancellationToken).ConfigureAwait(false);
    }

    private void LogCountsIfDue()
    {
        if (logger is not null && RelayStats.Total % CountsLogEvery == 0)
            logger.LogInformation("[VpnCarrier] relay counts per host: {Counts}", RelayStats.Summary());
    }

    private static void CloseLink(
        int id,
        ConcurrentDictionary<int, VpnRelayLink> links,
        ConcurrentDictionary<int, CancellationTokenSource> pendingOpens,
        bool finishWrites = false)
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
            if (finishWrites)
            {
                closed.Finish();
            }
            else
            {
                closed.Dispose();
            }
        }
    }

    private static void TrySendCloseInBackground(ClientWebSocket socket, VpnSocketSendGate send, int id) =>
        _ = TrySendTextAsync(socket, send, new { t = "close", id }, CancellationToken.None);

    private static async Task CopyToSocketAsync(
        ClientWebSocket socket,
        VpnSocketSendGate send,
        ConcurrentDictionary<int, VpnRelayLink> links,
        int id,
        Stream stream,
        VpnRelayThrottle throttle,
        Action relayed,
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

                relayed();
                await throttle.WaitAsync(read, cancellationToken).ConfigureAwait(false);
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
