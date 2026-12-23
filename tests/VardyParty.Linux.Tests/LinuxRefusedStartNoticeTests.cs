using System.ComponentModel;
using System.Diagnostics;
using AutoFixture;
using VardyParty.Linux.Services;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

public sealed class LinuxRefusedStartNoticeTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root;

    public LinuxRefusedStartNoticeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "vp-refused-notice-" + _fixture.Create<Guid>().ToString("N"));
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

    [Theory]
    [InlineData(false, ":0", null, true)]
    [InlineData(false, null, "wayland-0", true)]
    [InlineData(false, ":0", "wayland-0", true)]
    [InlineData(true, ":0", "wayland-0", false)]
    [InlineData(false, null, null, false)]
    [InlineData(false, "", "  ", false)]
    public void ShouldNotify_OnlyWithoutATerminalAndWithADesktopSession(bool errorIsTerminal, string? display, string? wayland, bool expected)
    {
        // Arrange — inputs from the theory

        // Act
        var result = LinuxRefusedStartNotice.ShouldNotify(errorIsTerminal, display, wayland);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void BuildStartInfo_PassesTheTextAsArgumentsNotThroughAShell()
    {
        // Arrange

        // Act
        var info = LinuxRefusedStartNotice.BuildStartInfo();

        // Assert
        Assert.Equal("notify-send", info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.Contains(LinuxRefusedStartNotice.Title, info.ArgumentList);
        Assert.Contains(LinuxRefusedStartNotice.Text, info.ArgumentList);
        Assert.Contains("already running", LinuxRefusedStartNotice.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TryShow_FromALauncherWithADesktop_StartsTheNotifierOnce()
    {
        // Arrange
        var launched = new List<ProcessStartInfo>();

        // Act
        var shown = LinuxRefusedStartNotice.TryShow(false, ":0", null, info =>
        {
            launched.Add(info);
            return true;
        });

        // Assert
        Assert.True(shown);
        Assert.Single(launched);
        Assert.Equal("notify-send", launched[0].FileName);
    }

    [Fact]
    public void TryShow_FromATerminalOrWithoutADesktop_DoesNotLaunchAnything()
    {
        // Arrange
        var launches = 0;
        Func<ProcessStartInfo, bool> launch = _ =>
        {
            launches++;
            return true;
        };

        // Act
        var fromTerminal = LinuxRefusedStartNotice.TryShow(true, ":0", null, launch);
        var noDesktop = LinuxRefusedStartNotice.TryShow(false, null, null, launch);

        // Assert
        Assert.False(fromTerminal);
        Assert.False(noDesktop);
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData(typeof(Win32Exception))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(PlatformNotSupportedException))]
    public void TryShow_WhenTheNotifierCannotBeStarted_IsSilentAndNeverThrows(Type failure)
    {
        // Arrange — no notify-send installed, or a confined snap that may not start it
        Func<ProcessStartInfo, bool> launch = _ => throw (Exception)Activator.CreateInstance(failure)!;

        // Act
        var error = Record.Exception(() => LinuxRefusedStartNotice.TryShow(false, ":0", null, launch));

        // Assert
        Assert.Null(error);
    }

    [Fact]
    public void ARefusedSecondStart_FromALauncher_StillRefusesAndPostsTheNotice()
    {
        // Arrange — the sequence MauiProgram runs: the guard refuses, stderr text exists, then the notice is tried
        var dir = Path.Combine(_root, "VardyParty");
        LinuxSingleInstanceGuard.TryAcquire(dir, out var first, out _);
        using var firstGuard = first;
        var launched = new List<ProcessStartInfo>();

        // Act
        var outcome = LinuxSingleInstanceGuard.TryAcquire(dir, out _, out var message);
        var shown = outcome == LinuxSingleInstanceOutcome.AlreadyRunning
            && LinuxRefusedStartNotice.TryShow(false, ":0", null, info =>
            {
                launched.Add(info);
                return true;
            });

        // Assert — the refusal and its stderr message are unchanged; the desktop gets the short notice
        Assert.Equal(LinuxSingleInstanceOutcome.AlreadyRunning, outcome);
        Assert.Contains("already running", message, StringComparison.Ordinal);
        Assert.True(shown);
        Assert.Single(launched);
    }
}
