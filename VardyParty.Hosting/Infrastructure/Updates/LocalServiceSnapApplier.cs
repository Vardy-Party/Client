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

    public bool CanInstall(DesktopUpdatePlatform platform) =>
        platform is DesktopUpdatePlatform.LinuxX64 or DesktopUpdatePlatform.LinuxArm64
        && LocalServiceSnapSideload.CanFirstInstall(
            File.Exists,
            LocalServiceSnapSideload.IsLocalServiceSnapInstalled);

    public Task ApplyAsync(
        string localPackagePath,
        LocalServiceUpdateOffer offer,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("LocalService snap apply is Linux only.");
        }

        return ApplyLinuxAsync(localPackagePath, cancellationToken);
    }

    [SupportedOSPlatform("linux")]
    private static async Task ApplyLinuxAsync(string localPackagePath, CancellationToken cancellationToken)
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

        // Drain pipes while waiting so a chatty pkexec/snap cannot fill the buffers and deadlock.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort; the polkit/snap child may already be gone.
            }

            throw;
        }

        var err = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(err)
                    ? $"LocalService snap install failed (exit {process.ExitCode})."
                    : err.Trim());
        }
    }
}
