using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#427: a loopback port for a tunnel program that must never be heard. <see cref="WireProxyHost"/> takes
/// any answer on its port as the program listening, and a port the system picked (asked for as 0) returns to the
/// pool every other test listens from, so one of them could answer for it. These ports are below the default
/// ranges the system hands out (Linux from 32768, Windows from 49152), so with those defaults nothing is given
/// one unasked.
/// </summary>
internal static class UnansweredLoopbackPort
{
    internal const int First = 21000;
    internal const int Last = 21999;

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
