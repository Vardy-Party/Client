using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

public enum RelayFault
{
    None,
    /// <summary>New connections are accepted and closed at once.</summary>
    Drop,
    /// <summary>New connections are reset (RST) at once.</summary>
    Reset,
    /// <summary>Every chunk is delayed by <see cref="TcpRelay.DelayMs"/>.</summary>
    Delay,
    /// <summary>Every chunk is written one byte at a time.</summary>
    PartialWrites,
}

/// <summary>
/// A TCP intermediary between a Client and the Server (or an Exit): forwards bytes, keeps a
/// copy of everything it saw in both directions (for cleartext secret scans), and injects
/// faults: drop, reset, delay, partial writes, and a flap that resets every live connection.
/// </summary>
public sealed class TcpRelay : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _target;
    private readonly MemoryStream _seen = new();
    private readonly ConcurrentDictionary<int, (TcpClient A, TcpClient B)> _live = new();
    private readonly CancellationTokenSource _stop = new();
    private int _next;
    private int _connections;

    public TcpRelay(IPAddress listen, IPEndPoint target)
    {
        _target = target;
        _listener = new TcpListener(listen, 0);
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public volatile RelayFault Fault;

    public int DelayMs { get; set; } = 1500;

    public int Connections => Volatile.Read(ref _connections);

    public long BytesSeen
    {
        get
        {
            lock (_seen)
            {
                return _seen.Length;
            }
        }
    }

    /// <summary>Whether <paramref name="secret"/> ever crossed this relay in cleartext (ASCII/UTF-8).</summary>
    public bool SawCleartext(string secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return false;
        }

        byte[] all;
        lock (_seen)
        {
            all = _seen.ToArray();
        }

        var needle = Encoding.UTF8.GetBytes(secret);
        return all.AsSpan().IndexOf(needle) >= 0;
    }

    public bool SawCleartextFragment(string secret, int fragment = 16) =>
        secret.Length >= fragment && SawCleartext(secret[..fragment]);

    /// <summary>Resets every live connection (carrier flap); new ones still pass.</summary>
    public void Flap()
    {
        foreach (var pair in _live.Values)
        {
            Abort(pair.A);
            Abort(pair.B);
        }

        _live.Clear();
    }

    private static void Abort(TcpClient c)
    {
        try
        {
            c.Client.LingerState = new LingerOption(true, 0);
            c.Close();
        }
        catch (Exception)
        {
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient a;
            try
            {
                a = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => HandleAsync(a));
        }
    }

    private async Task HandleAsync(TcpClient a)
    {
        var fault = Fault;
        if (fault == RelayFault.Drop)
        {
            a.Close();
            return;
        }

        if (fault == RelayFault.Reset)
        {
            Abort(a);
            return;
        }

        var b = new TcpClient();
        try
        {
            await b.ConnectAsync(_target);
        }
        catch (Exception)
        {
            Abort(a);
            b.Dispose();
            return;
        }

        var id = Interlocked.Increment(ref _next);
        _live[id] = (a, b);
        try
        {
            var up = PumpAsync(a.GetStream(), b.GetStream());
            var down = PumpAsync(b.GetStream(), a.GetStream());
            await Task.WhenAny(up, down);
        }
        finally
        {
            _live.TryRemove(id, out _);
            a.Dispose();
            b.Dispose();
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer, _stop.Token);
                if (n == 0)
                {
                    return;
                }

                lock (_seen)
                {
                    if (_seen.Length < 64 * 1024 * 1024)
                    {
                        _seen.Write(buffer, 0, n);
                    }
                }

                switch (Fault)
                {
                    case RelayFault.Delay:
                        await Task.Delay(DelayMs, _stop.Token);
                        await to.WriteAsync(buffer.AsMemory(0, n), _stop.Token);
                        break;
                    case RelayFault.PartialWrites:
                        for (var i = 0; i < n; i++)
                        {
                            await to.WriteAsync(buffer.AsMemory(i, 1), _stop.Token);
                            await to.FlushAsync(_stop.Token);
                        }

                        break;
                    default:
                        await to.WriteAsync(buffer.AsMemory(0, n), _stop.Token);
                        break;
                }
            }
        }
        catch (Exception)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        Flap();
        return ValueTask.CompletedTask;
    }
}
