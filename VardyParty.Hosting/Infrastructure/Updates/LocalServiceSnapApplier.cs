using System.Diagnostics;
using System.Runtime.Versioning;
using VardyParty.Presentation;

namespace VardyParty.Hosting;

/// <summary>Applies a downloaded <c>vardyparty-local-service</c> snap via pkexec.</summary>
public sealed class LocalServiceSnapApplier : ILocalServicePackageApplier
{
    public bool CanApply(DesktopUpdatePlatform platform) =>
        platform is DesktopUpdatePlatform.LinuxX64 or DesktopUpdatePlatform.LinuxArm64
        && LocalServiceSnapSideload.IsLocalServiceSnapInstalled();

    public Task ApplyAsync(
        string localPackagePath,
        LocalServiceUpdateOffer offer,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("LocalService snap apply is Linux only.");
        }

        ApplyLinux(localPackagePath, cancellationToken);
        return Task.CompletedTask;
    }

    [SupportedOSPlatform("linux")]
    private static void ApplyLinux(string localPackagePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(localPackagePath) || !File.Exists(localPackagePath))
        {
            throw new FileNotFoundException("Downloaded LocalService snap is missing.", localPackagePath);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var scriptPath = Path.Combine(
            Path.GetTempPath(),
            $"vardyparty-localservice-update-{Guid.NewGuid():N}.sh");
        File.WriteAllText(scriptPath, LocalServiceSnapSideload.BuildInstallScript());
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var start = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(scriptPath);
        start.ArgumentList.Add(Path.GetFullPath(localPackagePath));

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Failed to start the LocalService snap update helper.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            var err = process.StandardError.ReadToEnd();
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(err)
                    ? $"LocalService snap install failed (exit {process.ExitCode})."
                    : err.Trim());
        }
    }
}
