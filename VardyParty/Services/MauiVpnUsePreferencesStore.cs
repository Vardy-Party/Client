using Microsoft.Maui.Storage;
using VardyParty.Ports;

namespace VardyParty.MauiServices;

/// <summary>MAUI Preferences-backed "Use VPN" choice. No choice until the user makes one.</summary>
public sealed class MauiVpnUsePreferencesStore : IVpnUsePreferencesStore
{
    private const string PreferencesKey = "vardyparty_vpn_use_vpn";

    public bool? LoadUseVpn() => Preferences.ContainsKey(PreferencesKey) ? Preferences.Get(PreferencesKey, false) : null;

    public void SaveUseVpn(bool enabled) => Preferences.Set(PreferencesKey, enabled);

    private const string PickedByHandKey = "vardyparty_vpn_server_picked_by_hand";

    public bool LoadServerPickedByHand() => Preferences.Get(PickedByHandKey, false);

    public void SaveServerPickedByHand(bool pickedByHand) => Preferences.Set(PickedByHandKey, pickedByHand);
}
