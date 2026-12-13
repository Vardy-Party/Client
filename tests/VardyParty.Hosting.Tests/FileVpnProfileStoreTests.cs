using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class FileVpnProfileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-profile-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task LoadAsync_WhenTheFileIsMissing_ReturnsNull()
    {
        // Arrange
        var sut = new FileVpnProfileStore(Path.Combine(_root, "profile.conf"));

        // Act
        var loaded = await sut.LoadAsync();

        // Assert
        Assert.Null(loaded);
    }

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTripsTheProfile()
    {
        // Arrange
        var sut = new FileVpnProfileStore(Path.Combine(_root, "nested", "profile.conf"));
        var conf = "[Interface]\nPrivateKey = " + Convert.ToBase64String(new byte[32]) + "\n";

        // Act
        await sut.SaveAsync(conf);
        var loaded = await sut.LoadAsync();

        // Assert
        Assert.Equal(conf, loaded);
    }

    [Fact]
    public async Task SaveAsync_OnUnix_CreatesAnOwnerOnlyFile()
    {
        // Arrange — mode bits only exist on Unix.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_root, "profile.conf");
        var sut = new FileVpnProfileStore(path);

        // Act
        await sut.SaveAsync("[Interface]\n");

        // Assert
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task SaveAsync_WhenTheDestinationCannotBeWritten_DoesNotThrow()
    {
        // Arrange — the target path is an existing directory.
        var path = Path.Combine(_root, "profile.conf");
        Directory.CreateDirectory(path);
        var sut = new FileVpnProfileStore(path);

        // Act
        var error = await Record.ExceptionAsync(() => sut.SaveAsync("[Interface]\n"));

        // Assert
        Assert.Null(error);
    }

    [Fact]
    public async Task ClearAsync_RemovesTheProfile()
    {
        // Arrange
        var sut = new FileVpnProfileStore(Path.Combine(_root, "profile.conf"));
        await sut.SaveAsync("[Interface]\n");

        // Act
        await sut.ClearAsync();
        var loaded = await sut.LoadAsync();

        // Assert
        Assert.Null(loaded);
    }
}
