using System;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class WireProxyHostWorkDirectoryTests : IDisposable
{
    private const int DeadProcessId = 2_000_000_001;
    private const int CurrentProcessId = 4242;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-sweep-test-" + Guid.NewGuid().ToString("N"));

    public WireProxyHostWorkDirectoryTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Sweep_RemovesADirectoryWhoseProcessIsGone()
    {
        // Arrange
        var stale = Directory.CreateDirectory(Path.Combine(_root, $"vardy-vpn-{DeadProcessId}-aaaa")).FullName;

        // Act
        WireProxyHost.SweepStaleWorkDirectories(_root, CurrentProcessId, DateTime.UtcNow, _ => false, NullLogger.Instance);

        // Assert
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public void Sweep_KeepsThisProcessAndAnyOtherLiveProcess()
    {
        // Arrange
        var mine = Directory.CreateDirectory(Path.Combine(_root, $"vardy-vpn-{CurrentProcessId}-bbbb")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "vardy-vpn-777-cccc")).FullName;

        // Act
        WireProxyHost.SweepStaleWorkDirectories(_root, CurrentProcessId, DateTime.UtcNow, id => id == 777, NullLogger.Instance);

        // Assert
        Assert.True(Directory.Exists(mine));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void Sweep_RemovesALegacyDirectoryOlderThanThisProcess_AndKeepsANewerOne()
    {
        // Arrange
        var processStart = DateTime.UtcNow;
        var old = Directory.CreateDirectory(Path.Combine(_root, "vardy-vpn-0123456789abcdef0123456789abcdef")).FullName;
        Directory.SetLastWriteTimeUtc(old, processStart.AddHours(-1));
        var fresh = Directory.CreateDirectory(Path.Combine(_root, "vardy-vpn-fedcba9876543210fedcba9876543210")).FullName;
        Directory.SetLastWriteTimeUtc(fresh, processStart.AddMinutes(1));

        // Act
        WireProxyHost.SweepStaleWorkDirectories(_root, CurrentProcessId, processStart, _ => true, NullLogger.Instance);

        // Assert
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
    }

    [Fact]
    public void Sweep_IgnoresDirectoriesThatAreNotOurs()
    {
        // Arrange
        var unrelated = Directory.CreateDirectory(Path.Combine(_root, "photos")).FullName;

        // Act
        WireProxyHost.SweepStaleWorkDirectories(_root, CurrentProcessId, DateTime.UtcNow, _ => false, NullLogger.Instance);

        // Assert
        Assert.True(Directory.Exists(unrelated));
    }

    [Fact]
    public void Sweep_WhenTheRootDoesNotExist_DoesNothing()
    {
        // Arrange
        var missing = Path.Combine(_root, "missing");

        // Act
        var error = Record.Exception(() => WireProxyHost.SweepStaleWorkDirectories(
            missing, CurrentProcessId, DateTime.UtcNow, _ => false, NullLogger.Instance));

        // Assert
        Assert.Null(error);
    }
}
