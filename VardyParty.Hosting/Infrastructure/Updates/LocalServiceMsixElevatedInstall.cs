using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VardyParty.Hosting;

/// <summary>
/// First install of the Windows LocalService MSIX (Client#366). A package that carries a system service needs an
/// administrator, so an elevated Windows PowerShell installs it behind the usual Windows prompt. The downloaded
/// file sits where this user can change it, so the elevated side copies it to a folder only administrators can
/// change, checks the signer of that copy, and installs the copy.
/// </summary>
public static class LocalServiceMsixElevatedInstall
{
    public const int WrongSignerExitCode = 10;

    /// <summary>Win32 ERROR_CANCELLED: the viewer said no to the administrator prompt.</summary>
    private const int PromptDeclined = 1223;

    /// <param name="packagePath">The downloaded MSIX.</param>
    /// <param name="signerThumbprint">The certificate the running app is signed with.</param>
    /// <param name="workRoot">Where the elevated side makes its copy; null for the Windows temp folder.</param>
    public static string BuildScript(string packagePath, string signerThumbprint, string? workRoot = null)
    {
        if (signerThumbprint.Length == 0 || !signerThumbprint.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException("A certificate thumbprint is hex.", nameof(signerThumbprint));
        }

        var root = workRoot is null ? "(Join-Path $env:SystemRoot 'Temp')" : Quote(workRoot);
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $work = Join-Path {{root}} ('vardyparty-' + [guid]::NewGuid().ToString('N'))
            $code = 0
            try {
                New-Item -ItemType Directory -Path $work | Out-Null
                $copy = Join-Path $work 'localservice.msix'
                Copy-Item -LiteralPath {{Quote(packagePath)}} -Destination $copy
                $signature = Get-AuthenticodeSignature -LiteralPath $copy
                if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne '{{signerThumbprint}}') {
                    $code = {{WrongSignerExitCode}}
                } else {
                    Add-AppxPackage -Path $copy
                }
            } catch {
                $code = if ($_.Exception.HResult) { $_.Exception.HResult } else { 1 }
            } finally {
                Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
            }
            exit $code
            """;
    }

    /// <summary>Windows PowerShell by full path, elevated; the script travels on the command line, not in a file.</summary>
    public static ProcessStartInfo BuildStartInfo(string systemDirectory, string script) => new()
    {
        FileName = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
        Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand "
            + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
        UseShellExecute = true,
        Verb = "runas",
        WindowStyle = ProcessWindowStyle.Hidden,
    };

    public static string Describe(int exitCode) =>
        exitCode == WrongSignerExitCode
            ? "The downloaded Local Service package is not signed with this app's certificate."
            : "Local Service could not be installed (0x" + exitCode.ToString("X8", CultureInfo.InvariantCulture) + ").";

    /// <summary>Runs the elevated install and throws unless it succeeded.</summary>
    public static async Task RunAsync(
        string packagePath,
        string signerThumbprint,
        CancellationToken cancellationToken,
        Func<ProcessStartInfo, CancellationToken, Task<int>>? launch = null)
    {
        var start = BuildStartInfo(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            BuildScript(Path.GetFullPath(packagePath), signerThumbprint));
        int exitCode;
        try
        {
            exitCode = await (launch ?? LaunchAsync)(start, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PromptDeclined)
        {
            throw new InvalidOperationException("The administrator prompt was declined.", ex);
        }

        if (exitCode != 0)
        {
            throw new InvalidOperationException(Describe(exitCode));
        }
    }

    private static async Task<int> LaunchAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Windows PowerShell did not start.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>A PowerShell single-quoted literal. PowerShell also treats the curly quotes as quote marks.</summary>
    private static string Quote(string value)
    {
        var quoted = new StringBuilder("'");
        foreach (var c in value)
        {
            quoted.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                quoted.Append(c);
            }
        }

        return quoted.Append('\'').ToString();
    }
}
