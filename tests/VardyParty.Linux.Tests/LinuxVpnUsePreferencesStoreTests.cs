using System;
using System.IO;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Linux.Tests;

/// <summary>
/// The Linux head registers a <see cref="FileVpnUsePreferencesStore"/> under
/// <c>VardyParty/vpn-use-preferences.json</c>. Until the user picks, it must report no choice so the
/// shared coordinator can apply "on only when the profile is known to work".
/// </summary>
public sealed class LinuxVpnUsePreferencesStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vp-linux-vpn-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void LoadUseVpn_OnAFreshLinuxProfile_ReportsNoChoice()
    {
        // Arrange
        var sut = new FileVpnUsePreferencesStore(Path.Combine(_root, "VardyParty", "vpn-use-preferences.json"));

        // Act
        var choice = sut.LoadUseVpn();

        // Assert
        Assert.Null(choice);
    }

    [Fact]
    public void LoadUseVpn_WhenTheFileHasNoUseVpnKey_ReportsNoChoice()
    {
        // Arrange
        var path = Path.Combine(_root, "VardyParty", "vpn-use-preferences.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        var sut = new FileVpnUsePreferencesStore(path);

        // Act
        var choice = sut.LoadUseVpn();

        // Assert
        Assert.Null(choice);
    }

    [Fact]
    public void LoadUseVpn_AfterTheUserPicksOn_ReturnsTrueOnTheNextLaunch()
    {
        // Arrange
        var path = Path.Combine(_root, "VardyParty", "vpn-use-preferences.json");
        new FileVpnUsePreferencesStore(path).SaveUseVpn(true);

        // Act
        var choice = new FileVpnUsePreferencesStore(path).LoadUseVpn();

        // Assert
        Assert.True(choice);
    }
}
