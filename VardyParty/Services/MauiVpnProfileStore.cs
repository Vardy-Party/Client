using Microsoft.Maui.Storage;
using VardyParty.Hosting;

namespace VardyParty.MauiServices;

/// <summary>
/// Stores this device's Mullvad WireGuard configuration in OS-protected
/// SecureStorage (Windows DPAPI / Android Keystore).
/// </summary>
public sealed class MauiVpnProfileStore : IVpnProfileStore
{
    private const string ProfileKey = "vardyparty_vpn_profile_conf";

    public async Task<string?> LoadAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            var value = await SecureStorage.Default.GetAsync(ProfileKey).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveAsync(string conf, CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            await SecureStorage.Default.SetAsync(ProfileKey, conf).ConfigureAwait(false);
        }
        catch
        {
            // Persistence failure must never stop an active tunnel.
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            SecureStorage.Default.Remove(ProfileKey);
        }
        catch
        {
            // Ignore cleanup failure.
        }

        return Task.CompletedTask;
    }
}
