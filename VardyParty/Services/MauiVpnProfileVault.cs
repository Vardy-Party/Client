using Microsoft.Maui.Storage;
using VardyParty.Ports;

namespace VardyParty.MauiServices;

/// <summary>
/// The saved profiles, in OS-protected SecureStorage. Faults are not swallowed: the library
/// must never write a new list over one it could not read.
/// </summary>
public sealed class MauiVpnProfileVault : IVpnProfileVault
{
    private const string VaultKey = "vardyparty_vpn_profiles";

    public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
        SecureStorage.Default.GetAsync(VaultKey);

    public Task WriteAsync(string text, CancellationToken cancellationToken = default) =>
        SecureStorage.Default.SetAsync(VaultKey, text);
}
