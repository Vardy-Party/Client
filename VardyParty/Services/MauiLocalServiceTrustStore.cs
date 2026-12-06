using Microsoft.Maui.Storage;
using VardyParty.Ports;

namespace VardyParty.MauiServices;

/// <summary>
/// MAUI Preferences-backed LocalService pin (Android, Android TV, Windows, iOS, Mac Catalyst).
/// Stored as <c>sha256|instance|unixSeconds</c>. A value that cannot be parsed stays pinned to an
/// impossible fingerprint, so a corrupted pin refuses everything until the user resets trust.
/// </summary>
public sealed class MauiLocalServiceTrustStore : ILocalServiceTrustStore
{
    private const string PreferencesKey = "vardyparty_local_service_pin";

    public LocalServicePin? Load()
    {
        var raw = Preferences.Get(PreferencesKey, "");
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var parts = raw.Split('|');
        if (parts.Length == 3
            && LocalServiceTls.IsFingerprint(parts[0])
            && long.TryParse(parts[2], out var seconds))
        {
            return new LocalServicePin(
                parts[0],
                string.IsNullOrEmpty(parts[1]) ? null : parts[1],
                DateTimeOffset.FromUnixTimeSeconds(seconds));
        }

        return new LocalServicePin(LocalServiceTls.UnreadablePin, null, DateTimeOffset.MinValue);
    }

    public void Save(LocalServicePin? pin)
    {
        if (pin is null)
        {
            Preferences.Remove(PreferencesKey);
            return;
        }

        Preferences.Set(
            PreferencesKey,
            $"{pin.Sha256}|{pin.InstanceId?.Replace("|", "")}|{pin.TrustedAtUtc.ToUnixTimeSeconds()}");
    }
}
