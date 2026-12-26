using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;
using VardyParty.Auth;
using VardyParty.Presentation;

namespace VardyParty.Hosting;

/// <summary>Opens the presence socket. Production connects a <see cref="ClientWebSocket"/>.</summary>
public delegate Task<WebSocket> PresenceSocketConnect(Uri uri, string accessToken, CancellationToken cancellationToken);

/// <summary>
/// Follows <see cref="PresenceSession.Target"/> over the presence socket
/// (API docs/presence.md).
///
/// One loop owns each socket: it alone sends, closes and disposes it, so a
/// socket is closed exactly once and never from two threads
/// (dotnet/runtime#137872, Client#395). Lost connections are retried with a
/// growing delay. Nothing waits on this from the UI or the player.
/// </summary>
public sealed class PresenceSocketClient : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(20);

    /// <summary>Three pings unanswered: the connection is dead even if the socket has not noticed.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(65);

    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan LongestRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>A connection that lasted this long starts the delays over.</summary>
    public static readonly TimeSpan SettledAfter = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);
    private const int MessageLimit = 256 * 1024;

    private readonly PresenceSession _session;
    private readonly IAuthTokenProvider _tokens;
    private readonly PresenceSocketConnect _connect;
    private readonly Uri? _uri;
    private readonly ILogger<PresenceSocketClient> _logger;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _signal = new(0);
    private Task? _loop;
    private int _recycle;

    public PresenceSocketClient(
        PresenceSession session,
        IAuthTokenProvider tokens,
        PresenceSocketConnect connect,
        Uri? uri,
        ILogger<PresenceSocketClient> logger,
        TimeProvider? time = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _uri = uri;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// <c>wss://host/presence/socket?device=…</c>; null when no API is configured.
    /// The device id is this run's, so a second app on one account has its own place.
    /// </summary>
    public static Uri? SocketUri(string? apiBaseUrl, Guid device)
    {
        if (!Uri.TryCreate(apiBaseUrl?.Trim().TrimEnd('/') + "/presence/socket", UriKind.Absolute, out var http)
            || (http.Scheme != Uri.UriSchemeHttp && http.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return new UriBuilder(http)
        {
            Scheme = http.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Query = "device=" + device.ToString("N"),
        }.Uri;
    }

    public void Start()
    {
        if (_uri is null || _loop is not null)
        {
            return;
        }

        _session.TargetChanged += Wake;
        _loop = Task.Run(() => RunAsync(_stopping.Token));
    }

    /// <summary>The network path changed (VPN): connect again on the new one.</summary>
    public void Reconnect()
    {
        Interlocked.Exchange(ref _recycle, 1);
        Wake();
    }

    /// <summary>Tells the loop to leave; it says stop and closes its own socket.</summary>
    public void Dispose()
    {
        _session.TargetChanged -= Wake;
        _stopping.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }
    }

    private void Wake() => _signal.Release();

    private async Task RunAsync(CancellationToken stopping)
    {
        var delay = FirstRetryDelay;
        var refreshToken = false;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                while (!_session.Target.Connect)
                {
                    delay = FirstRetryDelay;
                    await _signal.WaitAsync(stopping).ConfigureAwait(false);
                }

                Interlocked.Exchange(ref _recycle, 0);
                using var connecting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                connecting.CancelAfter(TimeSpan.FromSeconds(30));
                var token = await _tokens.GetAccessTokenAsync(connecting.Token, refreshToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    var socket = await _connect(_uri!, token, connecting.Token).ConfigureAwait(false);
                    var started = _time.GetTimestamp();
                    refreshToken = false;
                    await RunConnectionAsync(socket, stopping).ConfigureAwait(false);
                    if (_time.GetElapsedTime(started) >= SettledAfter)
                    {
                        delay = FirstRetryDelay;
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A refused token shows up here too: fetch a new one next time.
                refreshToken = ex.Message.Contains("401", StringComparison.Ordinal);
                _logger.LogDebug(ex, "[Presence] Connection failed");
            }

            if (stopping.IsCancellationRequested)
            {
                break;
            }

            if (!_session.Target.Connect || Interlocked.Exchange(ref _recycle, 0) == 1)
            {
                continue;
            }

            try
            {
                await WaitToRetryAsync(delay, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = delay * 2 > LongestRetryDelay ? LongestRetryDelay : delay * 2;
        }
    }

    /// <summary>Ends early only when the connection is no longer wanted or the network path changed.</summary>
    private async Task WaitToRetryAsync(TimeSpan delay, CancellationToken stopping)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var elapsed = Task.Delay(delay, _time, wait.Token);
        while (_session.Target.Connect && Volatile.Read(ref _recycle) == 0)
        {
            var woken = _signal.WaitAsync(wait.Token);
            if (await Task.WhenAny(elapsed, woken).ConfigureAwait(false) == elapsed)
            {
                break;
            }
        }

        wait.Cancel();
        stopping.ThrowIfCancellationRequested();
    }

    /// <summary>The socket's whole life. The only place it is closed or disposed.</summary>
    private async Task RunConnectionAsync(WebSocket socket, CancellationToken stopping)
    {
        using var receiving = new CancellationTokenSource();
        using var waits = new CancellationTokenSource();
        Task<string?>? receive = null;
        try
        {
            receive = ReceiveAsync(socket, receiving.Token);
            var ping = Task.Delay(PingInterval, _time, waits.Token);
            var woken = _signal.WaitAsync(waits.Token);
            var stopped = Cancelled(stopping, waits.Token);
            var lastHeard = _time.GetTimestamp();
            var reported = false;
            string? match = null;
            while (true)
            {
                var target = _session.Target;
                if (!target.Connect || stopping.IsCancellationRequested || Volatile.Read(ref _recycle) == 1)
                {
                    // Leaving on purpose says so; a new network path resumes silently.
                    if (match is not null && (!target.Connect || stopping.IsCancellationRequested))
                    {
                        await SendAsync(socket, PresenceProtocol.Stop).ConfigureAwait(false);
                    }

                    await CloseAsync(socket, receive).ConfigureAwait(false);
                    return;
                }

                // After every connect the app says where it is, "stop" included.
                if (!reported || target.Match != match)
                {
                    match = target.Match;
                    reported = true;
                    await SendAsync(socket, match is null ? PresenceProtocol.Stop : PresenceProtocol.Watch(match))
                        .ConfigureAwait(false);
                }

                var done = await Task.WhenAny(receive, ping, woken, stopped)
                    .ConfigureAwait(false);
                if (done == receive)
                {
                    var text = await receive.ConfigureAwait(false);
                    if (text is null)
                    {
                        return;
                    }

                    lastHeard = _time.GetTimestamp();
                    _session.Receive(PresenceProtocol.Parse(text));
                    receive = ReceiveAsync(socket, receiving.Token);
                }
                else if (done == ping)
                {
                    if (_time.GetElapsedTime(lastHeard) >= SilenceLimit)
                    {
                        _logger.LogDebug("[Presence] No answer to pings; reconnecting");
                        return;
                    }

                    await SendAsync(socket, PresenceProtocol.Ping).ConfigureAwait(false);
                    ping = Task.Delay(PingInterval, _time, waits.Token);
                }
                else if (done == woken)
                {
                    woken = _signal.WaitAsync(waits.Token);
                }
            }
        }
        finally
        {
            waits.Cancel();
            // Cancelling a pending receive aborts the socket; wait for it before disposing.
            receiving.Cancel();
            if (receive is not null)
            {
                try
                {
                    await receive.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The receive ends with the connection.
                }
            }

            socket.Dispose();
            _session.Disconnected();
        }
    }

    private static async Task Cancelled(CancellationToken stopping, CancellationToken waits)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping, waits);
        await Task.Delay(Timeout.Infinite, either.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static async Task SendAsync(WebSocket socket, string text)
    {
        using var timeout = new CancellationTokenSource(IoTimeout);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token)
            .ConfigureAwait(false);
    }

    private static async Task CloseAsync(WebSocket socket, Task<string?> receive)
    {
        using var timeout = new CancellationTokenSource(IoTimeout);
        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token)
                .ConfigureAwait(false);
            // Let the other end answer, so the last message is not cut off.
            await receive.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Closing is best effort; the caller disposes the socket either way.
        }
    }

    /// <summary>One whole text message, or null when the connection closed.</summary>
    private static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (message.Length > MessageLimit)
            {
                return null;
            }

            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }
}
