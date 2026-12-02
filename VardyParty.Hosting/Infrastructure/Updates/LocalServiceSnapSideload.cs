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
