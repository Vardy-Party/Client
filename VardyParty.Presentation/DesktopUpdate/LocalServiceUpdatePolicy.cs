using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace VardyParty.Presentation;

/// <summary>
/// Same-machine LocalService update selection: catalog row by platform, semver
/// compare against discovered <c>/health</c> version, localhost/LAN host gate.
/// </summary>
public static class LocalServiceUpdatePolicy
{
    public const string CatalogPath = "/api/installers/helpers";

    public static string? CatalogKey(DesktopUpdatePlatform platform) =>
        platform switch
        {
            DesktopUpdatePlatform.Windows => "windows",
            DesktopUpdatePlatform.LinuxX64 => "linux",
            DesktopUpdatePlatform.LinuxArm64 => "linuxArm64",
            _ => null,
        };

    public static string DefaultAssetFileName(DesktopUpdatePlatform platform) =>
        platform switch
        {
            DesktopUpdatePlatform.Windows => "VardyParty.LocalService-win-x64.msix",
            DesktopUpdatePlatform.LinuxX64 => "vardyparty-local-service_amd64.snap",
            DesktopUpdatePlatform.LinuxArm64 => "vardyparty-local-service_arm64.snap",
            _ => "localservice-update.bin",
        };

    /// <summary>True when <paramref name="published"/> is a newer semver than <paramref name="installed"/>.</summary>
    public static bool IsNewerVersion(string? published, string? installed)
    {
        if (!TryParseSemVer(published, out var next))
        {
            return false;
        }

        if (!TryParseSemVer(installed, out var current))
        {
            // Unknown install still allows an offer when the catalog has a parseable version.
            return true;
        }

        return next.CompareTo(current) > 0;
    }

    public static bool TryParseSemVer(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var plus = trimmed.IndexOf('+');
        if (plus >= 0)
        {
            trimmed = trimmed[..plus];
        }

        var dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            trimmed = trimmed[..dash];
        }

        if (!Version.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        version = parsed.Build < 0
            ? new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0))
            : parsed;
        return true;
    }

    public static LocalServiceUpdateOffer? SelectOffer(
        HelpersCatalogResponse catalog,
        string? installedVersion,
        DesktopUpdatePlatform platform)
    {
        var key = CatalogKey(platform);
        if (key is null)
        {
            return null;
        }

        if (!catalog.TryGetEntry(key, out var entry)
            || string.IsNullOrWhiteSpace(entry.Version)
            || string.IsNullOrWhiteSpace(entry.DownloadPath))
        {
            return null;
        }

        if (!IsNewerVersion(entry.Version, installedVersion))
        {
            return null;
        }

        var path = entry.DownloadPath.Trim();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        return new LocalServiceUpdateOffer(
            entry.Version.Trim(),
            path,
            DefaultAssetFileName(platform),
            platform);
    }

    /// <summary>
    /// LocalService base URL is this machine (loopback or a local NIC address).
    /// </summary>
    public static bool IsSameMachineHost(string? serviceBaseUrl)
    {
        if (!Uri.TryCreate(serviceBaseUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.Trim();
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var target))
        {
            try
            {
                var addresses = Dns.GetHostAddresses(host);
                return addresses.Any(IsLocalAddress);
            }
            catch
            {
                return false;
            }
        }

        return IsLocalAddress(target);
    }

    public static bool IsAllowedApiDownloadUrl(string? url, string? apiBaseUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var api))
        {
            return false;
        }

        return uri.Host.Equals(api.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLocalAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var uni in nic.GetIPProperties().UnicastAddresses)
            {
                if (uni.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
                    && uni.Address.Equals(address))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>JSON body of <c>GET /api/installers/helpers</c>.</summary>
public sealed class HelpersCatalogResponse
{
    [JsonPropertyName("windows")]
    public HelperCatalogEntryResponse? Windows { get; set; }

    [JsonPropertyName("linux")]
    public HelperCatalogEntryResponse? Linux { get; set; }

    [JsonPropertyName("linuxArm64")]
    public HelperCatalogEntryResponse? LinuxArm64 { get; set; }

    public bool TryGetEntry(string key, out HelperCatalogEntryResponse entry)
    {
        HelperCatalogEntryResponse? found = key switch
        {
            "windows" => Windows,
            "linux" => Linux,
            "linuxArm64" => LinuxArm64,
            _ => null,
        };
        entry = found!;
        return found is not null;
    }
}

public sealed class HelperCatalogEntryResponse
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("downloadPath")]
    public string? DownloadPath { get; set; }
}
