using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

public static class Net
{
    /// <summary>
    /// Whether scenarios may listen on a local-network address. The protocol requires the
    /// Exit's <c>listenHost</c> to be a local-network literal, and the 426 rule needs a
    /// non-loopback peer. On Windows a new LAN listener raises a firewall prompt, so it is
    /// opt-in there (CONFORMANCE_ALLOW_LAN=1, e.g. on a CI runner); elsewhere it is on.
    /// </summary>
    public static bool LanAllowed =>
        Environment.GetEnvironmentVariable("CONFORMANCE_ALLOW_LAN") is { } v
            ? v == "1"
            : !OperatingSystem.IsWindows();

    public const string LanSkipReason =
        "needs a local-network listener (Exit listenHost / non-loopback peer); set CONFORMANCE_ALLOW_LAN=1 (Windows raises a firewall prompt)";

    private static readonly Lazy<IPAddress?> Lan = new(FindLanAddress);

    public static IPAddress? LanAddress => Lan.Value;

    public static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    private static IPAddress? FindLanAddress()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            if (nic.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) || nic.Name.StartsWith("veth", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var a in nic.GetIPProperties().UnicastAddresses)
            {
                var ip = a.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var b = ip.GetAddressBytes();
                if (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168))
                {
                    return ip;
                }
            }
        }

        return null;
    }
}
