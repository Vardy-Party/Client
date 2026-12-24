using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using VardyParty.Hosting;

namespace VardyParty.MauiServices;

/// <summary>
/// Stores this device's Mullvad WireGuard configuration in OS-protected
/// SecureStorage (Windows DPAPI / Android Keystore).
/// </summary>
public sealed class MauiVpnProfileStore(ILogger<MauiVpnProfileStore> logger) : IVpnProfileStore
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The type only: a message could quote what was stored.
            logger.LogWarning("[VPN] the saved profile could not be read: {Error}", ex.GetType().Name);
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Persistence failure must never stop an active tunnel.
            logger.LogWarning("[VPN] the profile could not be saved: {Error}", ex.GetType().Name);
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        try
        {
            SecureStorage.Default.Remove(ProfileKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("[VPN] the saved profile could not be removed: {Error}", ex.GetType().Name);
        }

        return Task.CompletedTask;
    }
}
