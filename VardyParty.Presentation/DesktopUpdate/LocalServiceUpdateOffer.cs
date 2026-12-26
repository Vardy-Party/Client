namespace VardyParty.Presentation;

/// <summary>
/// Published LocalService helper to apply: newer than the discovered install, or, with
/// <paramref name="FirstInstall"/>, for a machine that has none (Client#367).
/// </summary>
public sealed record LocalServiceUpdateOffer(
    string Version,
    string DownloadPath,
    string AssetFileName,
    DesktopUpdatePlatform Platform,
    bool FirstInstall = false);
