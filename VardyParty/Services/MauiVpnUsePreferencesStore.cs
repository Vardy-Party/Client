using Microsoft.Maui.Storage;
using VardyParty.Ports;

namespace VardyParty.MauiServices;

/// <summary>MAUI Preferences-backed "Use VPN" choice. Default ON.</summary>
public sealed class MauiVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private const string PreferencesKey = "vardyparty_vpn_use_vpn";

    public bool LoadUseVpn() => Preferences.Get(PreferencesKey, true);

    public void SaveUseVpn(bool enabled) => Preferences.Set(PreferencesKey, enabled);
}
