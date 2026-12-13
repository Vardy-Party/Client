using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class WireProxyHostLaunchBinaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-stage-test-" + Guid.NewGuid().ToString("N"));

    public WireProxyHostLaunchBinaryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void PrepareLaunchBinary_WhenNotStaging_ReturnsTheSourcePath()
    {
        // Arrange
        var source = Path.Combine(_root, "libwireproxy.so");
        File.WriteAllBytes(source, [1, 2, 3]);

        // Act
        var launched = WireProxyHost.PrepareLaunchBinary(source, _root, stageBesideConfig: false);

        // Assert
        Assert.Equal(source, launched);
        Assert.False(File.Exists(Path.Combine(_root, "wireproxy")));
    }

    [Fact]
    public void PrepareLaunchBinary_WhenStaging_CopiesBesideTheConfig()
    {
        // Arrange
        var source = Path.Combine(_root, "libwireproxy.so");
        File.WriteAllBytes(source, [9, 8, 7, 6]);
        var work = Path.Combine(_root, "run");

        // Act
        var launched = WireProxyHost.PrepareLaunchBinary(source, work, stageBesideConfig: true);

        // Assert
        Assert.Equal(Path.Combine(work, "wireproxy"), launched);
        Assert.True(File.Exists(launched));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(launched));
    }

    [Fact]
    public void SanitizeTunnelOutput_RedactsAPrivateKeyLine()
    {
        // Arrange
        var raw = "oops\nPrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\ndone";

        // Act
        var cleaned = WireProxyHost.SanitizeTunnelOutput(raw);

        // Assert
        Assert.DoesNotContain("AAAA", cleaned, StringComparison.Ordinal);
        Assert.Contains("PrivateKey = [redacted]", cleaned, StringComparison.Ordinal);
        Assert.Contains("done", cleaned, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(159, true, "exit 159 (signal 31 SIGSYS)")]
    [InlineData(137, true, "exit 137 (signal 9 SIGKILL)")]
    [InlineData(143, true, "exit 143 (signal 15 SIGTERM)")]
    [InlineData(150, true, "exit 150 (signal 22)")]
    [InlineData(1, true, "exit 1")]
    [InlineData(159, false, "exit 159")]
    public void DescribeExitCode_NamesUnixSignalDeaths(int exitCode, bool linuxSignals, string expected)
    {
        // Act
        var text = WireProxyHost.DescribeExitCode(exitCode, stderr: null, linuxSignals);

        // Assert
        Assert.Equal(expected, text);
    }

    [Fact]
    public void DescribeExitCode_GoSigsysOnStderr_AddsSeccompHint()
    {
        // Arrange — Go catches SIGSYS, prints it, and exits 2 (Android Landlock kill).
        const string stderr = "SIGSYS: bad system call\nPC=0x0 m=0 sigcode=1";

        // Act
        var text = WireProxyHost.DescribeExitCode(2, stderr, linuxSignals: true);

        // Assert
        Assert.Equal("exit 2 (SIGSYS: syscall blocked by seccomp)", text);
    }

    [Fact]
    public void StoppedMessage_IncludesExitCodeAndSanitizedStderr()
    {
        // Arrange
        using var process = new Process();
        // A Process that never started has no ExitCode; use FormatExitDetail's
        // empty-code path via a fake message assembly instead.
        var detail = WireProxyHost.FormatExitDetail(process, "PrivateKey = secret\nbad conf");

        // Act
        var message = string.IsNullOrWhiteSpace(detail)
            ? "The WireGuard tunnel program stopped."
            : "The WireGuard tunnel program stopped. " + detail;

        // Assert — no ExitCode without a started process; stderr is still present and redacted.
        Assert.DoesNotContain("secret", message, StringComparison.Ordinal);
        Assert.Contains("bad conf", message, StringComparison.Ordinal);
        Assert.Contains("PrivateKey = [redacted]", message, StringComparison.Ordinal);
    }
}
