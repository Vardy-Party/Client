namespace VardyParty.Presentation;

public sealed class NullLocalServicePackageApplier : ILocalServicePackageApplier
{
    public bool CanApply(DesktopUpdatePlatform platform) => false;

    public Task ApplyAsync(
        string localPackagePath,
        LocalServiceUpdateOffer offer,
        CancellationToken cancellationToken) =>
        throw new PlatformNotSupportedException("LocalService package apply is not available on this head.");
}
