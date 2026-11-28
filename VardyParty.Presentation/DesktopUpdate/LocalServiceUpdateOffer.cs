namespace VardyParty.Presentation;

/// <summary>Published LocalService helper that is newer than the discovered install.</summary>
public sealed record LocalServiceUpdateOffer(
    string Version,
    string DownloadPath,
    string AssetFileName,
    DesktopUpdatePlatform Platform);
