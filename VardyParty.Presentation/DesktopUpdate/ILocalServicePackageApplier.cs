namespace VardyParty.Presentation;

/// <summary>Applies a downloaded LocalService installer on this machine (MSIX or snap).</summary>
public interface ILocalServicePackageApplier
{
    /// <summary>True when this machine can apply a LocalService package of the given kind.</summary>
    bool CanApply(DesktopUpdatePlatform platform);

    /// <summary>True when the helper is not installed here and this machine can install it for the first time.</summary>
    bool CanInstall(DesktopUpdatePlatform platform) => false;

    Task ApplyAsync(string localPackagePath, LocalServiceUpdateOffer offer, CancellationToken cancellationToken);
}
