namespace VardyParty.Hosting;

/// <summary>
/// Sideloads the LocalService snap (<c>vardyparty-local-service</c>) while the
/// Client keeps running. Same <c>pkexec snap install --dangerous --classic</c>
/// pattern as Client self-update, without waiting for this process to exit.
/// </summary>
public static class LocalServiceSnapSideload
{
    public const string SnapName = "vardyparty-local-service";

    public static bool IsLocalServiceSnapInstalled()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "snap",
                ArgumentList = { "list", SnapName },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// A first install needs snapd and the password prompt, and no helper snap yet. The installed check alone
    /// is not enough: it also answers no where there is no snapd.
    /// </summary>
    public static bool CanFirstInstall(Func<string, bool> fileExists, Func<bool> isInstalled) =>
        fileExists("/usr/bin/snap") && fileExists("/usr/bin/pkexec") && !isInstalled();

    /// <summary>What to tell the viewer when the install script fails. pkexec exits 126 or 127 without consent.</summary>
    public static string DescribeInstallFailure(int exitCode, string? errorOutput) => exitCode switch
    {
        126 or 127 => "The administrator password prompt was cancelled or refused.",
        _ when !string.IsNullOrWhiteSpace(errorOutput) => errorOutput.Trim(),
        _ => $"LocalService snap install failed (exit {exitCode}).",
    };

    public static string BuildInstallScript() =>
        $"""
        #!/bin/sh
        trap '' HUP TERM
        set -eu
        package="$1"
        status=0
        pkexec snap install --dangerous --classic "$package" || status=$?
        rm -f "$package" "$0"
        exit "$status"
        """;
}
