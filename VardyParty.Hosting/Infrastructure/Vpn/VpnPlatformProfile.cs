using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace VardyParty.Hosting;

/// <summary>
/// What a Client platform does in the VPN protocol: whether it can run the tunnel and
/// supply the exit, whether it may ask the user for a profile file, and whether it is
/// focus-keyed (keeps the shared key while in front on its own tunnel, gives it up in the
/// background). Every head registers its profile through <see cref="VpnPlatformServiceCollectionExtensions.AddVpnPlatform"/>,
/// so protocol conformance runs build exactly the same composition per platform.
/// </summary>
public sealed record VpnPlatformProfile(
    string Name,
    bool CanSupply,
    bool CanPromptForProfile,
    bool KeepsKeyWhileFocused)
{
    /// <summary>Android TV: supplies, takes the profile from the Server (no file picker), focus-keyed.</summary>
    public static readonly VpnPlatformProfile AndroidTv = new("android-tv", true, false, true);

    /// <summary>Android phone or tablet: supplies, may prompt for a profile, focus-keyed.</summary>
    public static readonly VpnPlatformProfile Android = new("android", true, true, true);

    /// <summary>Windows desktop: supplies, may prompt, not focus-keyed.</summary>
    public static readonly VpnPlatformProfile Windows = new("windows", true, true, false);

    /// <summary>Linux desktop: supplies, may prompt, not focus-keyed.</summary>
    public static readonly VpnPlatformProfile Linux = new("linux", true, true, false);

    /// <summary>iOS and Mac Catalyst: cannot run the tunnel program, so never supply.</summary>
    public static readonly VpnPlatformProfile Apple = new("apple", false, false, false);

    public static IReadOnlyList<VpnPlatformProfile> All { get; } = [AndroidTv, Android, Windows, Linux, Apple];

    /// <summary>The profile for the device this process runs on.</summary>
    public static VpnPlatformProfile ForCurrentDevice(bool isTv)
    {
        if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS())
        {
            return Apple;
        }

        if (OperatingSystem.IsAndroid())
        {
            return isTv ? AndroidTv : Android;
        }

        return OperatingSystem.IsWindows() ? Windows : Linux;
    }

    public static VpnPlatformProfile? FromName(string? name) =>
        All.FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public IVpnSupplyGate ToSupplyGate() =>
        new FixedVpnSupplyGate(CanSupply, CanPromptForProfile, KeepsKeyWhileFocused);
}

public static class VpnPlatformServiceCollectionExtensions
{
    /// <summary>
    /// Registers the platform's VPN profile and its supply gate. The factory runs on first
    /// use, so a head may decide late (Android learns whether it is a TV after startup).
    /// </summary>
    public static IServiceCollection AddVpnPlatform(this IServiceCollection services, Func<VpnPlatformProfile> profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        services.RemoveAll<VpnPlatformProfile>();
        services.RemoveAll<IVpnSupplyGate>();
        services.AddSingleton(_ => profile());
        services.AddSingleton(sp => sp.GetRequiredService<VpnPlatformProfile>().ToSupplyGate());
        services.TryAddSingleton<VardyParty.Ports.IVpnProfileValidator, WireGuardConfValidator>();
        return services;
    }
}
