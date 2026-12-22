using AutoFixture;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

public sealed class LinuxSingleInstanceGuardTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root;

    public LinuxSingleInstanceGuardTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "vp-single-instance-" + _fixture.Create<Guid>().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string ConfigDir(string name) => Path.Combine(_root, name, "VardyParty");

    [Fact]
    public void TryAcquire_TheFirstInstance_HoldsTheFolderAndWritesItsPid()
    {
        // Arrange
        var dir = ConfigDir("first");

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var guard, out var message);

        // Assert
        using (guard)
        {
            Assert.Equal(LinuxSingleInstanceOutcome.Acquired, outcome);
            Assert.NotNull(guard);
            Assert.Null(message);
            Assert.True(File.Exists(Path.Combine(dir, LinuxSingleInstanceGuard.LockFileName)));
            Assert.Equal(
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                File.ReadAllText(Path.Combine(dir, LinuxSingleInstanceGuard.PidFileName)));
        }
    }

    [Fact]
    public void TryAcquire_ARefusedSecondInstance_NamesTheRunningProcessAndTheCommand()
    {
        // Arrange
        var dir = ConfigDir("named");
        LinuxSingleInstanceGuard.TryAcquire(dir, out var first, out _);
        using var firstGuard = first;

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out _, out var message, commandName: "vardyparty");

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.AlreadyRunning, outcome);
        Assert.Contains($"(process {Environment.ProcessId})", message, StringComparison.Ordinal);
        Assert.EndsWith("XDG_CONFIG_HOME=/some/other/folder vardyparty", message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAcquire_WhenThePidFileIsStale_TheRefusalDoesNotNameADeadProcess()
    {
        // Arrange
        var dir = ConfigDir("stale");
        LinuxSingleInstanceGuard.TryAcquire(dir, out var first, out _);
        using var firstGuard = first;
        File.WriteAllText(Path.Combine(dir, LinuxSingleInstanceGuard.PidFileName), "2147483646");

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out _, out var message);

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.AlreadyRunning, outcome);
        Assert.DoesNotContain("(process", message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAcquire_WhenAnOldLockFileIsLeftBehindByACrash_TheNextInstanceStarts()
    {
        // Arrange — the file exists with a dead pid next to it, but nobody holds the lock
        var dir = ConfigDir("crashed");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, LinuxSingleInstanceGuard.LockFileName), "leftover");
        File.WriteAllText(Path.Combine(dir, LinuxSingleInstanceGuard.PidFileName), "2147483646");

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var guard, out var message);

        // Assert
        using (guard)
        {
            Assert.Equal(LinuxSingleInstanceOutcome.Acquired, outcome);
            Assert.Null(message);
        }
    }

    [Fact]
    public void TryAcquire_WhenTheLockCannotBeOpenedForAnotherReason_StartsAnyway()
    {
        // Arrange — a DIRECTORY where the lock file should be: the open fails, but it is not contention
        var dir = ConfigDir("not-contention");
        Directory.CreateDirectory(Path.Combine(dir, LinuxSingleInstanceGuard.LockFileName));

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var guard, out var message);

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.Unavailable, outcome);
        Assert.Null(guard);
        Assert.Null(message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("VardyParty")]
    [InlineData("relative/VardyParty")]
    public void TryAcquire_WhenTheConfigPathIsEmptyOrRelative_DoesNothing(string path)
    {
        // Arrange — HOME unset gives a relative path; a lock in the working directory would guard nothing

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(path, out var guard, out var message);

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.Unavailable, outcome);
        Assert.Null(guard);
        Assert.Null(message);
        Assert.False(File.Exists(Path.Combine(path, LinuxSingleInstanceGuard.LockFileName)));
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(11, true)]
    [InlineData(5, false)]
    [InlineData(30, false)]
    [InlineData(24, false)]
    public void IsContention_IsAnExplicitMatchOnTheLockContentionCodesOnly(int hresult, bool expected)
    {
        // Arrange
        var exception = new IOException("x", hresult);

        // Act
        var result = LinuxSingleInstanceGuard.IsContention(exception);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void TryAcquire_WhenAnotherProcessHoldsTheFlock_IsRefused()
    {
        // Arrange — a real second process holding the lock the way another Client would (Linux only: needs flock(1))
        var dir = ConfigDir("two-process");
        Directory.CreateDirectory(dir);
        var lockPath = Path.Combine(dir, LinuxSingleInstanceGuard.LockFileName);
        System.Diagnostics.Process? holder = null;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("flock", $"-n \"{lockPath}\" sleep 30")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                holder = null;
            }
        }

        if (holder is null)
        {
            return;
        }

        try
        {
            Thread.Sleep(500);

            // Act
            var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var guard, out var message);

            // Assert
            guard?.Dispose();
            Assert.Equal(LinuxSingleInstanceOutcome.AlreadyRunning, outcome);
            Assert.Contains(dir, message, StringComparison.Ordinal);
        }
        finally
        {
            holder.Kill();
            holder.Dispose();
        }
    }

    [Fact]
    public void TryAcquire_ASecondInstanceInTheSameFolder_IsRefusedWithAMessageThatNamesTheFolderAndTheFix()
    {
        // Arrange
        var dir = ConfigDir("shared");
        LinuxSingleInstanceGuard.TryAcquire(dir, out var first, out _);
        using var firstGuard = first;

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var second, out var message);

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.AlreadyRunning, outcome);
        Assert.Null(second);
        Assert.NotNull(message);
        Assert.Contains(dir, message, StringComparison.Ordinal);
        Assert.Contains("XDG_CONFIG_HOME", message, StringComparison.Ordinal);
        Assert.Contains("already running", message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryAcquire_AfterTheFirstInstanceEnds_AnotherCanStart()
    {
        // Arrange
        var dir = ConfigDir("released");
        LinuxSingleInstanceGuard.TryAcquire(dir, out var first, out _);
        first!.Dispose();

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out var next, out var message);

        // Assert
        using (next)
        {
            Assert.Equal(LinuxSingleInstanceOutcome.Acquired, outcome);
            Assert.Null(message);
        }
    }

    [Fact]
    public void TryAcquire_AnIsolatedInstanceWithItsOwnConfigHome_RunsBesideTheFirst()
    {
        // Arrange — the documented way to run a second instance: its own XDG_CONFIG_HOME
        LinuxSingleInstanceGuard.TryAcquire(ConfigDir("home-a"), out var first, out _);
        using var firstGuard = first;

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(ConfigDir("home-b"), out var second, out _);

        // Assert
        using (second)
        {
            Assert.Equal(LinuxSingleInstanceOutcome.Acquired, outcome);
        }
    }

    [Fact]
    public void TryAcquire_WhenTheFolderCannotBeMade_DoesNotBlockStartup()
    {
        // Arrange — a FILE where the config folder's parent should be
        var blocker = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(blocker, "x");

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(Path.Combine(blocker, "VardyParty"), out var guard, out var message);

        // Assert
        Assert.Equal(LinuxSingleInstanceOutcome.Unavailable, outcome);
        Assert.Null(guard);
        Assert.Null(message);
    }

    [Theory]
    [InlineData(1234, "(process 1234)")]
    [InlineData(null, "already running with")]
    public void RefusalMessage_NamesTheRunningProcessWhenKnown(int? pid, string expectedPart)
    {
        // Arrange
        var dir = "/home/user/.config/VardyParty";

        // Act
        var message = LinuxSingleInstanceGuard.RefusalMessage(dir, pid);

        // Assert
        Assert.Contains(expectedPart, message, StringComparison.Ordinal);
        Assert.Contains(dir, message, StringComparison.Ordinal);
    }
}
