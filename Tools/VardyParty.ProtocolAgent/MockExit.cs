using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VardyParty.ProtocolAgent;

/// <summary>
/// Mock Exit: stands in for the WireGuard tunnel program's local HTTP CONNECT proxy. Each
/// CONNECT target is opened (to a mapped loopback endpoint), refused (502), failed (reset)
/// or delayed, by host rule. Unmapped targets open to a local sink that accepts and discards,
/// so nothing ever leaves this machine. Records every open for assertions.
/// </summary>
public sealed class MockExit : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ExitRule> _rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _opens = new();
    private readonly ConcurrentDictionary<int, TcpClient> _live = new();
    private TcpListener? _listener;
    private TcpListener? _sink;
    private CancellationTokenSource? _stop;
    private int _nextId;

    public int Port { get; private set; }

    public IReadOnlyCollection<string> Opens => _opens.ToArray();

    public void SetRule(string hostPort, ExitRule rule) => _rules[hostPort] = rule;

    public void ClearRules() => _rules.Clear();

    public void Start(int port)
    {
        _stop = new CancellationTokenSource();
        _sink ??= StartSink();
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_listener, _stop.Token);
    }

    /// <summary>Carrier flap: every live tunnelled connection is reset, the listener stays.</summary>
    public void Flap()
    {
        foreach (var pair in _live)
        {
            try
            {
                pair.Value.Client.LingerState = new LingerOption(true, 0);
                pair.Value.Close();
            }
            catch (Exception)
            {
                // Already gone.
            }
        }

        _live.Clear();
    }

    public void Stop()
    {
        _stop?.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
        }

        _listener = null;
        Flap();
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        _sink?.Stop();
        _sink = null;
        return ValueTask.CompletedTask;
    }

    private TcpListener StartSink()
    {
        var sink = new TcpListener(IPAddress.Loopback, 0);
        sink.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await sink.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var buffer = new byte[4096];
                        try
                        {
                            var stream = client.GetStream();
                            while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0)
                            {
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                });
            }
        });
        return sink;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            _ = HandleAsync(client, stop);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken stop)
    {
        var id = Interlocked.Increment(ref _nextId);
        _live[id] = client;
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream, stop).ConfigureAwait(false);
                var first = head.Split("\r\n", 2)[0].Split(' ');
                if (first.Length < 2 || !string.Equals(first[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteAsync(stream, "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n", stop).ConfigureAwait(false);
                    return;
                }

                var target = first[1];
                _opens.Enqueue(target);
                var host = target[..target.LastIndexOf(':')];
                var rule = _rules.TryGetValue(target, out var exact) ? exact
                    : _rules.TryGetValue(host, out var byHost) ? byHost
                    : ExitRule.Sink;
                if (rule.DelayMs > 0)
                {
                    await Task.Delay(rule.DelayMs, stop).ConfigureAwait(false);
                }

                switch (rule.Kind)
                {
                    case ExitRuleKind.Refuse:
                        await WriteAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n", stop).ConfigureAwait(false);
                        return;
                    case ExitRuleKind.Fail:
                        client.Client.LingerState = new LingerOption(true, 0);
                        return;
                }

                var to = rule.Kind == ExitRuleKind.Open && rule.To is not null
                    ? rule.To
                    : (IPEndPoint)_sink!.LocalEndpoint;
                using var upstream = new TcpClient();
                await upstream.ConnectAsync(to, stop).ConfigureAwait(false);
                await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", stop).ConfigureAwait(false);
                var up = upstream.GetStream();
                var a = stream.CopyToAsync(up, stop);
                var b = up.CopyToAsync(stream, stop);
                await Task.WhenAny(a, b).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Peer gone or flapped.
        }
        finally
        {
            _live.TryRemove(id, out _);
        }
    }

    private static async Task<string> ReadHeadAsync(NetworkStream stream, CancellationToken stop)
    {
        var bytes = new List<byte>(512);
        var one = new byte[1];
        while (bytes.Count < 16 * 1024)
        {
            if (await stream.ReadAsync(one, stop).ConfigureAwait(false) == 0)
            {
                break;
            }

            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static Task WriteAsync(NetworkStream stream, string text, CancellationToken stop) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), stop).AsTask();
}

public enum ExitRuleKind
{
    Sink,
    Open,
    Refuse,
    Fail,
}

public sealed record ExitRule(ExitRuleKind Kind, IPEndPoint? To = null, int DelayMs = 0)
{
    public static readonly ExitRule Sink = new(ExitRuleKind.Sink);
}
