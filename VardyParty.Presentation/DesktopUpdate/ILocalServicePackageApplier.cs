namespace VardyParty.Presentation;

/// <summary>Applies a downloaded LocalService installer on this machine (MSIX or snap).</summary>
public interface ILocalServicePackageApplier
{
    /// <summary>True when this machine can apply a LocalService package of the given kind.</summary>
    bool CanApply(DesktopUpdatePlatform platform);

    Task ApplyAsync(string localPackagePath, LocalServiceUpdateOffer offer, CancellationToken cancellationToken);
}
