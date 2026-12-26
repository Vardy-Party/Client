using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Hosting;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#373: root installs the self-update on Linux, so it is downloaded where no other account can touch it.
/// </summary>
public sealed class SelfUpdateDownloadFolderTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _prefix = $"vardyparty-373-test-{Guid.NewGuid():N}-";
    private readonly List<string> _packages = [];
    private readonly List<UnixFileMode> _modes = [];
    private AppReleaseVersion? _pending;
    private Exception? _applyFailure;

    [Fact]
    public async Task Install_DownloadsIntoANewFolderOnlyThisUserCanOpen()
    {
        // Arrange
        using var sut = Service();

        // Act
        await sut.InstallAsync(Offer(), CancellationToken.None);
        await sut.InstallAsync(Offer(), CancellationToken.None);

        // Assert
        var first = Path.GetDirectoryName(_packages[0])!;
        var second = Path.GetDirectoryName(_packages[1])!;
        Assert.NotEqual(first, second);
        Assert.StartsWith(_prefix, Path.GetFileName(first), StringComparison.Ordinal);
        Assert.All(_modes, mode => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode));
        // The install is still reading the file when the call returns, so it stays.
        Assert.True(File.Exists(_packages[1]));
    }

    [Fact]
    public async Task Install_WhenTheApplyFails_LeavesNothingBehind()
    {
        // Arrange
        _applyFailure = new InvalidOperationException(_fixture.Create<string>());
        using var sut = Service();

        // Act
        var error = await Record.ExceptionAsync(() => sut.InstallAsync(Offer(), CancellationToken.None));

        // Assert
        Assert.Same(_applyFailure, error);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_packages[0])));
    }

    /// <summary>Business rule: nothing without a good signature reaches the installer on Linux.</summary>
    [Fact]
    public async Task Install_OnLinuxWithoutASignature_AppliesNothingAndLeavesNothing()
    {
        // Arrange
        using var sut = Service();
        sut.Platform = DesktopUpdatePlatform.LinuxX64;

        // Act
        var error = await Record.ExceptionAsync(() => sut.InstallAsync(Offer(), CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Empty(_packages);
        Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), _prefix + "*"));
    }

    [Fact]
    public async Task AnAppliedUpdate_ClearsTheFolderItWasDownloadedInto()
    {
        // Arrange
        var offer = Offer();
        using var sut = Service();
        await sut.InstallAsync(offer, CancellationToken.None);
        using var relaunched = Service(running: offer.Version);
        relaunched.Platform = DesktopUpdatePlatform.Windows;

        // Act
        relaunched.Start();

        // Assert
        Assert.False(Directory.Exists(Path.GetDirectoryName(_packages[0])));
    }

    /// <summary>Business rule: /tmp is shared, so Linux never deletes folders it finds there by name.</summary>
    [Theory]
    [InlineData(DesktopUpdatePlatform.LinuxX64)]
    [InlineData(DesktopUpdatePlatform.LinuxArm64)]
    public async Task AnAppliedUpdate_OnLinuxLeavesFoldersItFindsInTmp(DesktopUpdatePlatform platform)
    {
        // Arrange
        var offer = Offer();
        using var sut = Service();
        await sut.InstallAsync(offer, CancellationToken.None);
        using var relaunched = Service(running: offer.Version);
        relaunched.Platform = platform;

        // Act
        relaunched.Start();

        // Assert
        Assert.True(File.Exists(_packages[0]));
    }

    /// <summary>
    /// End to end where there is a POSIX shell (CI's Linux runners): download, then the real install script with
    /// stand-ins for pkexec and snap. It installs from the private folder and removes it.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task TheInstallScript_InstallsTheDownloadAndRemovesItsFolder()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var tools = Directory.CreateTempSubdirectory(_prefix + "tools-").FullName;
        var log = Path.Combine(tools, "log");
        foreach (var name in new[] { "pkexec", "snap" })
        {
            var stub = Path.Combine(tools, name);
            await File.WriteAllTextAsync(stub, $"#!/bin/sh\necho \"{name} $*\" >> '{log}'\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var sut = Service();
        await sut.InstallAsync(Offer(), CancellationToken.None);
        var package = _packages[0];
        await File.WriteAllTextAsync(package + MinisignHashed.SignatureSuffix, _fixture.Create<string>());
        var script = Path.Combine(tools, "apply.sh");
        await File.WriteAllTextAsync(script, LinuxSnapSideload.BuildWaitInstallRelaunchScript().ReplaceLineEndings("\n"));
        var start = new ProcessStartInfo("/bin/sh") { ArgumentList = { script, int.MaxValue.ToString(), package } };
        start.Environment["PATH"] = tools + ":/usr/bin:/bin";

        // Act
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync();

        // Assert
        Assert.Equal(0, process.ExitCode);
        Assert.Contains($"pkexec snap install --dangerous --classic {package}", await File.ReadAllTextAsync(log), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(package)));
        Directory.Delete(tools, recursive: true);
    }

    public void Dispose()
    {
        foreach (var directory in Directory.GetDirectories(Path.GetTempPath(), _prefix + "*"))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DesktopUpdateOffer Offer() => new(
        "v9.8.7-b6",
        "fixture-app.snap",
        "https://github.com/fixture/fixture/releases/download/v9.8.7-b6/fixture-app.snap",
        new AppReleaseVersion(9, 8, 7, 6),
        DateTimeOffset.UnixEpoch);

    private GitHubDesktopUpdateService Service(AppReleaseVersion? running = null)
    {
        var http = _fixture.GetMock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(GitHubDesktopUpdateService.AssetHttpClientName))
            .Returns(() => new HttpClient(new Asset()));
        var version = _fixture.GetMock<IRunningAppVersion>();
        version.Setup(v => v.Current).Returns(running ?? new AppReleaseVersion(1, 0, 0, 0));
        var applier = _fixture.GetMock<IDesktopPackageApplier>();
        applier.Setup(a => a.ApplyAsync(It.IsAny<string>(), It.IsAny<DesktopUpdateOffer>(), It.IsAny<CancellationToken>()))
            .Returns((string path, DesktopUpdateOffer _, CancellationToken _) =>
            {
                _packages.Add(path);
                if (!OperatingSystem.IsWindows())
                {
                    _modes.Add(File.GetUnixFileMode(Path.GetDirectoryName(path)!));
                }

                return _applyFailure is null
                    ? Task.FromResult(new DesktopApplyResult(CallerShouldQuit: false))
                    : Task.FromException<DesktopApplyResult>(_applyFailure);
            });
        var pending = _fixture.GetMock<IDesktopPendingUpdateStore>();
        pending.Setup(s => s.Write(It.IsAny<AppReleaseVersion>())).Callback((AppReleaseVersion v) => _pending = v);
        pending.Setup(s => s.Read()).Returns(() => _pending);
        return new GitHubDesktopUpdateService(
            http.Object,
            version.Object,
            applier.Object,
            pending.Object,
            _fixture.GetMock<IDesktopAppQuitter>().Object,
            NullLogger<GitHubDesktopUpdateService>.Instance)
        {
            Platform = DesktopUpdatePlatform.Windows,
            DownloadFolderPrefix = _prefix,
        };
    }

    private sealed class Asset : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("update-bytes") });
    }
}
