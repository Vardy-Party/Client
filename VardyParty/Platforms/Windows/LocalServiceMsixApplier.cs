using VardyParty.Hosting;
using VardyParty.Presentation;
using Windows.Management.Deployment;

namespace VardyParty.Platforms.Windows;

/// <summary>
/// Applies a LocalService MSIX on this machine without restarting the Client: an update of the installed
/// helper (same publisher), or a first install behind the administrator prompt (Client#366).
/// </summary>
public sealed class LocalServiceMsixApplier : ILocalServicePackageApplier
{
    public const string PackageName = LocalServiceMsixElevatedInstall.PackageName;

    public bool CanApply(DesktopUpdatePlatform platform) =>
        platform == DesktopUpdatePlatform.Windows && FindInstalledPackage() is not null;

    public bool CanInstall(DesktopUpdatePlatform platform) =>
        platform == DesktopUpdatePlatform.Windows && FindInstalledPackage() is null;

    public async Task ApplyAsync(
        string localPackagePath,
        LocalServiceUpdateOffer offer,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(localPackagePath) || !File.Exists(localPackagePath))
        {
            throw new FileNotFoundException("Downloaded LocalService MSIX is missing.", localPackagePath);
        }

        if (offer.FirstInstall)
        {
            // The helper must come from whoever signed this app; the elevated side checks the same again.
            MsixPackageSignature.EnsureDownloadedMatchesInstalled(localPackagePath);
            await LocalServiceMsixElevatedInstall.RunAsync(
                    localPackagePath,
                    MsixPackageSignature.InstalledSignerThumbprint(),
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var installed = FindInstalledPackage()
            ?? throw new InvalidOperationException(
                "VardyParty Local Service MSIX is not installed on this machine.");

        EnsureDownloadedMatchesInstalled(localPackagePath, installed);

        var packageUri = new Uri(Path.GetFullPath(localPackagePath));
        var manager = new PackageManager();
        var result = await manager.AddPackageAsync(
                packageUri,
                Array.Empty<Uri>(),
                DeploymentOptions.ForceApplicationShutdown | DeploymentOptions.ForceTargetApplicationShutdown)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        if (result.ExtendedErrorCode is { HResult: not 0 } error)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(result.ErrorText)
                    ? $"LocalService MSIX update failed (0x{error.HResult:X8})."
                    : result.ErrorText,
                error);
        }
    }

    internal static global::Windows.ApplicationModel.Package? FindInstalledPackage()
    {
        try
        {
            var manager = new PackageManager();
            foreach (var package in manager.FindPackagesForUser(string.Empty))
            {
                if (string.Equals(package.Id.Name, PackageName, StringComparison.OrdinalIgnoreCase))
                {
                    return package;
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static void EnsureDownloadedMatchesInstalled(
        string downloadedMsixPath,
        global::Windows.ApplicationModel.Package installed)
    {
        var installedSignature = Path.Combine(installed.InstalledLocation.Path, "AppxSignature.p7x");
        if (!File.Exists(installedSignature))
        {
            throw new InvalidOperationException(
                "Installed LocalService has no AppxSignature.p7x; refusing to apply an MSIX update.");
        }

        using var installedCert = MsixPackageSignature.ReadSigner(File.ReadAllBytes(installedSignature));
        using var downloadedCert = MsixPackageSignature.ReadSigner(
            MsixPackageSignature.ReadSignatureFromMsix(downloadedMsixPath));
        MsixSignerPin.EnsureSameSigner(
            installed.Id.Publisher,
            MsixSignerPin.ThumbprintOf(installedCert),
            downloadedCert.Subject,
            MsixSignerPin.ThumbprintOf(downloadedCert));
    }
}
