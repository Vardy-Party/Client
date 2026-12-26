using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// Client#366: the Windows first install runs elevated, so it installs only a copy that nothing else can change
/// and that carries this app's signature.
/// </summary>
public sealed class InstallLocalServiceWindowsTests
{
    private const string Thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheElevatedStart_UsesSystemPowerShellAndCarriesTheScriptItself()
    {
        // Arrange
        var script = _fixture.Create<string>();

        // Act
        var start = LocalServiceMsixElevatedInstall.BuildStartInfo("system-folder", script);

        // Assert
        Assert.Equal("runas", start.Verb);
        Assert.True(start.UseShellExecute);
        Assert.StartsWith("system-folder", start.FileName, StringComparison.Ordinal);
        var encoded = start.Arguments[(start.Arguments.LastIndexOf(' ') + 1)..];
        Assert.Equal(script, Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
    }

    /// <summary>Business rule: what is checked and what is installed are the same administrator-only copy.</summary>
    [Fact]
    public void TheScript_InstallsTheCopyItCheckedNotTheDownload()
    {
        // Arrange
        const string download = @"C:\fixture\it's here\helper.msix";

        // Act
        var script = LocalServiceMsixElevatedInstall.BuildScript(download, Thumbprint);

        // Assert
        Assert.Contains(@"'C:\fixture\it''s here\helper.msix'", script, StringComparison.Ordinal);
        Assert.Contains("Get-AuthenticodeSignature -LiteralPath $copy", script, StringComparison.Ordinal);
        Assert.Contains("Add-AppxPackage -Path $copy", script, StringComparison.Ordinal);
        Assert.Contains($"-ne '{Thumbprint}'", script, StringComparison.Ordinal);
        Assert.Contains("-cne 'VardyParty.LocalService'", script, StringComparison.Ordinal);
    }

    /// <summary>Business rule: nothing the user can change decides what the elevated shell runs.</summary>
    [Fact]
    public void TheScript_UsesOnlyTheModulesAndTempFolderWindowsOwns()
    {
        // Arrange
        var download = _fixture.Create<string>();

        // Act
        var script = LocalServiceMsixElevatedInstall.BuildScript(download, Thumbprint);

        // Assert
        Assert.StartsWith(@"$env:PSModulePath = ""$PSHOME\Modules""", script, StringComparison.Ordinal);
        Assert.Contains("GetFolderPath('Windows')", script, StringComparison.Ordinal);
        Assert.DoesNotContain("$env:SystemRoot", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AThumbprintThatIsNotHex_IsRefused()
    {
        // Arrange
        var thumbprint = "x'; Remove-Item";

        // Act
        var error = Record.Exception(() => LocalServiceMsixElevatedInstall.BuildScript("helper.msix", thumbprint));

        // Assert
        Assert.IsType<ArgumentException>(error);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(LocalServiceMsixElevatedInstall.WrongSignerExitCode, "not signed with this app's certificate")]
    [InlineData(LocalServiceMsixElevatedInstall.WrongPackageExitCode, "is not Local Service")]
    [InlineData(unchecked((int)0x80073CF3), "0x80073CF3")]
    public async Task TheInstall_ReportsTheElevatedResult(int exitCode, string? expected)
    {
        // Arrange
        Task<int> Launch(ProcessStartInfo start, CancellationToken token) => Task.FromResult(exitCode);

        // Act
        var error = await Record.ExceptionAsync(
            () => LocalServiceMsixElevatedInstall.RunAsync("helper.msix", Thumbprint, CancellationToken.None, Launch));

        // Assert
        if (expected is null)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.Contains(expected, error!.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ADeclinedPrompt_IsSaidAsSuch()
    {
        // Arrange
        Task<int> Launch(ProcessStartInfo start, CancellationToken token) => throw new Win32Exception(1223);

        // Act
        var error = await Record.ExceptionAsync(
            () => LocalServiceMsixElevatedInstall.RunAsync("helper.msix", Thumbprint, CancellationToken.None, Launch));

        // Assert
        Assert.Contains("declined", error!.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// End to end on Windows: the real script in real Windows PowerShell, not elevated, given an unsigned file.
    /// It stops at the signature check, so nothing is installed. Other platforms have no such shell.
    /// </summary>
    [Fact(Timeout = 90000)]
    public async Task TheRealScript_RefusesAnUnsignedPackageAndCleansUp()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("vardyparty-366-test-").FullName;
        var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var package = Path.Combine(root, "unsigned.msix");
        await File.WriteAllTextAsync(package, _fixture.Create<string>());
        var start = LocalServiceMsixElevatedInstall.BuildStartInfo(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            LocalServiceMsixElevatedInstall.BuildScript(package, Thumbprint, work));
        start.Verb = "";
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        // A test host started from PowerShell 7 passes its module path on, which Windows PowerShell cannot load.
        start.Environment.Remove("PSModulePath");

        // Act
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();

        // Assert
        Assert.Equal(LocalServiceMsixElevatedInstall.WrongSignerExitCode, process.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(work));
        Directory.Delete(root, recursive: true);
    }
}
