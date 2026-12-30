using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// A loopback stand-in for the API's PresenceHub (API docs/presence.md): the
/// upgrade, roster on connect and change, join and leave to viewers of the same
/// match, ping/pong. The bearer token names the viewer.
/// </summary>
internal sealed class FakePresenceServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private readonly List<Connection> _connections = [];
    private readonly Task _accepting;

    public FakePresenceServer()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>Every message received, as "viewer:text".</summary>
    public ConcurrentQueue<string> Received { get; } = new();

    public Dictionary<string, string> Nicknames { get; } = new();

    /// <summary>Sends to every open socket, as the hub does on a save.</summary>
    public void Broadcast(string text)
    {
        lock (_gate)
        {
            foreach (var connection in _connections)
            {
                Send(connection, text);
            }
        }
    }

    /// <summary>Drops every connection without a close frame, as a lost network would.</summary>
    public void DropAll()
    {
        lock (_gate)
        {
            foreach (var connection in _connections)
            {
                connection.Client.Client.LingerState = new LingerOption(true, 0);
                connection.Client.Close();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        _listener.Stop();
        DropAll();
        await _accepting;
        _stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Connection? connection = null;
        try
        {
            var stream = client.GetStream();
            var request = new StringBuilder();
            var one = new byte[1];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stopping.Token) == 0)
                {
                    return;
                }

                request.Append((char)one[0]);
            }

            var headers = request.ToString().Split("\r\n").Skip(1)
                .Where(line => line.Contains(':'))
                .ToDictionary(line => line[..line.IndexOf(':')], line => line[(line.IndexOf(':') + 1)..].Trim(),
                    StringComparer.OrdinalIgnoreCase);
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), _stopping.Token);

            using var socket = WebSocket.CreateFromStream(
                stream, new WebSocketCreationOptions { IsServer = true });
            connection = new Connection(client, socket, headers["Authorization"]["Bearer ".Length..]);
            lock (_gate)
            {
                _connections.Add(connection);
                Send(connection, Roster(connection.Viewer));
            }

            var buffer = new byte[4096];
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), _stopping.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _stopping.Token);
                    return;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                lock (_gate)
                {
                    Received.Enqueue($"{connection.Viewer}:{text}");
                    Handle(connection, text);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException
            or ObjectDisposedException)
        {
        }
        finally
        {
            if (connection is not null)
            {
                // A dropped connection says nothing to anyone.
                lock (_gate)
                {
                    _connections.Remove(connection);
                }
            }

            client.Dispose();
        }
    }

    private void Handle(Connection from, string text)
    {
        if (text == "ping")
        {
            Send(from, "pong");
            return;
        }

        using var document = JsonDocument.Parse(text);
        var match = document.RootElement.GetProperty("t").GetString() == "watch"
            ? document.RootElement.GetProperty("match").GetString()
            : null;
        var previous = from.Match;
        if (previous == match)
        {
            return;
        }

        from.Match = match;
        if (previous is not null)
        {
            Tell("leave", previous, from.Viewer);
        }

        if (match is not null)
        {
            Tell("join", match, from.Viewer);
        }

        foreach (var other in _connections.Where(c => c.Viewer != from.Viewer))
        {
            Send(other, Roster(other.Viewer));
        }
    }

    private void Tell(string type, string match, string viewer)
    {
        var notice = JsonSerializer.Serialize(new { t = type, match, nickname = Nicknames.GetValueOrDefault(viewer) });
        foreach (var other in _connections.Where(c => c.Viewer != viewer && c.Match == match))
        {
            Send(other, notice);
        }
    }

    private string Roster(string viewer) => JsonSerializer.Serialize(new
    {
        t = "roster",
        matches = _connections.Where(c => c.Viewer != viewer && c.Match is not null)
            .GroupBy(c => c.Match!)
            .ToDictionary(g => g.Key, g => g.Select(c => Nicknames.GetValueOrDefault(c.Viewer)).ToArray()),
    });

    private void Send(Connection to, string text)
    {
        try
        {
            to.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, _stopping.Token)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
        }
    }

    private sealed class Connection(TcpClient client, WebSocket socket, string viewer)
    {
        public TcpClient Client { get; } = client;
        public WebSocket Socket { get; } = socket;
        public string Viewer { get; } = viewer;
        public string? Match { get; set; }
    }
}
