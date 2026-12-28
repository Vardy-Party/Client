using System;
using System.IO;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class FileVpnUsePreferencesStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-vpn-use-pref-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void SaveUseVpn_KeepsTheHandPickedServer()
    {
        // Arrange
        var path = Path.Combine(_root, "vpn-use-preferences.json");
        var sut = new FileVpnUsePreferencesStore(path);
        sut.SaveServerPickedByHand(true);

        // Act
        sut.SaveUseVpn(false);

        // Assert
        Assert.True(new FileVpnUsePreferencesStore(path).LoadServerPickedByHand());
    }

    [Fact]
    public void LoadUseVpn_WhenFileIsMissing_ReturnsNoChoice()
    {
        // Arrange
        var sut = new FileVpnUsePreferencesStore(Path.Combine(_root, "vpn-use-preferences.json"));

        // Act
        var choice = sut.LoadUseVpn();

        // Assert — never default to on: with no choice the coordinator follows the profile.
        Assert.Null(choice);
    }

    [Fact]
    public void SaveUseVpn_FalseThenLoad_ReturnsFalse()
    {
        // Arrange
        var path = Path.Combine(_root, "nested", "vpn-use-preferences.json");
        var sut = new FileVpnUsePreferencesStore(path);

        // Act
        sut.SaveUseVpn(false);
        var loaded = sut.LoadUseVpn();

        // Assert
        Assert.False(loaded);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void SaveUseVpn_TrueAfterFalse_ReturnsTrue()
    {
        // Arrange
        var path = Path.Combine(_root, "vpn-use-preferences.json");
        var sut = new FileVpnUsePreferencesStore(path);
        sut.SaveUseVpn(false);

        // Act
        sut.SaveUseVpn(true);
        var loaded = sut.LoadUseVpn();

        // Assert
        Assert.True(loaded);
    }

    [Fact]
    public void LoadUseVpn_WhenFileIsCorrupt_FailsSafeToFalse()
    {
        // Arrange
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "vpn-use-preferences.json");
        File.WriteAllText(path, "{truncated");
        var sut = new FileVpnUsePreferencesStore(path);

        // Act
        var loaded = sut.LoadUseVpn();

        // Assert
        Assert.False(loaded);
    }

    [Fact]
    public void LoadUseVpn_WhenFileIsNullJson_FailsSafeToFalse()
    {
        // Arrange
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "vpn-use-preferences.json");
        File.WriteAllText(path, "null");
        var sut = new FileVpnUsePreferencesStore(path);

        // Act
        var loaded = sut.LoadUseVpn();

        // Assert
        Assert.False(loaded);
    }

    [Fact]
    public void SaveUseVpn_WhenDestinationCannotBeWritten_DoesNotThrowAndCleansTempFile()
    {
        // Arrange — the target path is an existing directory.
        var path = Path.Combine(_root, "vpn-use-preferences.json");
        Directory.CreateDirectory(path);
        Exception? logged = null;
        var sut = new FileVpnUsePreferencesStore(path, (_, ex) => logged = ex);

        // Act
        var error = Record.Exception(() => sut.SaveUseVpn(false));

        // Assert
        Assert.Null(error);
        Assert.NotNull(logged);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }
}
