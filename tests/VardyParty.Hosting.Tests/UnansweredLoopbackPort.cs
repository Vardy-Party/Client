using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#427: a loopback port for a tunnel program that must never be heard. <see cref="WireProxyHost"/> sends
/// a request to its port until the program answers (Client#430), and a port the system picked (asked for as 0)
/// returns to the pool every other test listens from, so one of them would be sent it. These ports are below the default
/// ranges the system hands out (Linux from 32768, Windows from 49152), so with those defaults nothing is given
/// one unasked.
/// </summary>
internal static class UnansweredLoopbackPort
{
    internal const int First = 21000;
    internal const int Last = 21999;

    /// <summary>Test classes that use these ports run one at a time, so none holds a port another picked.</summary>
    internal const string Collection = "unanswered loopback ports";

    /// <summary>A port in the range that nothing holds or answers on now.</summary>
    internal static async Task<int> PickAsync()
    {
        for (var port = First; port <= Last; port++)
        {
            // Windows binds 127.0.0.1 beside another program's 0.0.0.0 listener, so a bind alone is not enough.
            if (CanBind(port) && !await AnswersAsync(port))
            {
                return port;
            }
        }

        throw new InvalidOperationException("No free loopback port below the system's own ranges.");
    }

    private static bool CanBind(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<bool> AnswersAsync(int port)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>
/// The real host, started on an unanswered port whatever the coordinator asks for: 25345 can be busy, and the
/// host then takes a port from the system's range.
/// </summary>
internal sealed class OnAnUnansweredPort(WireProxyHost inner) : IVpnTunnelProgram, IVpnTunnelRetry
{
    public int HttpPort => inner.HttpPort;

    public event Action? ExitedUnexpectedly
    {
        add => inner.ExitedUnexpectedly += value;
        remove => inner.ExitedUnexpectedly -= value;
    }

    public async Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken) =>
        await inner.StartAsync(conf, await UnansweredLoopbackPort.PickAsync(), cancellationToken);

    public async Task RetryStartAsync(string conf, int httpPort, CancellationToken cancellationToken) =>
        await inner.RetryStartAsync(conf, await UnansweredLoopbackPort.PickAsync(), cancellationToken);

    public Task StopAsync() => inner.StopAsync();

    public void Dispose() => inner.Dispose();
}
