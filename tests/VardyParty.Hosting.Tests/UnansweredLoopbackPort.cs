using System;
using System.Net;
using System.Net.Sockets;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#427: a loopback port for a tunnel program that must never be heard. <see cref="WireProxyHost"/> takes
/// any answer on its port as the program listening, and a port the system picked (asked for as 0) returns to the
/// pool every other test listens from, so one of them could answer for it. These ports are below the ranges the
/// system hands out (Linux from 32768, Windows from 49152), so nothing is ever given one unasked.
/// </summary>
internal static class UnansweredLoopbackPort
{
    internal const int First = 21000;
    internal const int Last = 21999;

    /// <summary>A port in the range that nothing holds now.</summary>
    internal static int Pick()
    {
        for (var port = First; port <= Last; port++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // Held by something else on this machine.
            }
        }

        throw new InvalidOperationException("No free loopback port below the system's own ranges.");
    }
}
