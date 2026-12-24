using System;
using System.IO;

namespace VardyParty.Hosting;

/// <summary>
/// Why a host could not be opened through the VPN tunnel, as LocalService accepts it on
/// <c>open-failed</c> (local-service#49). The patched tunnel program names it in a response
/// header; an exit device passes the header on. Only the four values below ever leave this
/// device: anything else is treated as no reason.
/// </summary>
internal static class VpnOpenFailure
{
    public const string HeaderName = "X-Vardy-Open-Failed";

    public const string Dns = "dns";
    public const string Refused = "refused";
    public const string Timeout = "timeout";
    public const string NoRoute = "no-route";

    /// <summary>The reason named in a CONNECT response header block, or null.</summary>
    public static string? FromResponseHeader(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line.AsSpan(0, colon).Equals(HeaderName, StringComparison.OrdinalIgnoreCase))
            {
                return Known(line[(colon + 1)..].Trim());
            }
        }

        return null;
    }

    /// <summary>
    /// The reason a dial failed, or null when it is not known. A refusal from the tunnel carries
    /// its own; otherwise only our own open timeout tells us anything (a socket error here is
    /// about reaching the proxy, not the host).
    /// </summary>
    public static string? From(Exception exception, bool timedOut) =>
        timedOut ? Timeout : (exception as VpnTunnelRefusedException)?.Reason;

    private static string? Known(string value) => value switch
    {
        Dns => Dns,
        Refused => Refused,
        Timeout => Timeout,
        NoRoute => NoRoute,
        _ => null
    };
}

/// <summary>A tunnel proxy answered CONNECT with a failure.</summary>
internal sealed class VpnTunnelRefusedException(string message, string? reason) : IOException(message)
{
    public string? Reason { get; } = reason;
}
