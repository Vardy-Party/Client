using System;
using System.IO;
using AutoFixture;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Moq;
using VardyParty.HomeUi;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#300: closing the desktop window stops playback before anything that makes the close wait.</summary>
public sealed class PlaybackWindowCloseTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void ClosingTheWindow_StopsPlayback()
    {
        // Arrange
        var stops = 0;
        var window = new Window();
        window.StopPlaybackOnClose(() => stops++);
        var whileOpen = stops;

        // Act
        ((IWindow)window).Destroying();

        // Assert
        Assert.Equal(0, whileOpen);
        Assert.Equal(1, stops);
    }

    [Fact]
    public void TheProcessEndingAfterTheWindowClosed_DoesNotStopPlaybackAgain()
    {
        // Arrange - the window and the process report through the same one-shot.
        var stops = 0;
        var sut = PlaybackWindowClose.Once(() => stops++);
        sut();

        // Act
        sut();

        // Assert
        Assert.Equal(1, stops);
    }

    [Fact]
    public void APlayerThatCannotStop_DoesNotBreakTheClose()
    {
        // Arrange
        var window = new Window();
        window.StopPlaybackOnClose(() => throw new InvalidOperationException(_fixture.Create<string>()));

        // Act
        var error = Record.Exception(() => ((IWindow)window).Destroying());

        // Assert
        Assert.Null(error);
    }

    [Fact]
    public void TheLinuxHead_StopsPlaybackBeforeItReleasesTheVpn()
    {
        // Arrange — the head cannot be loaded here, so its source is read.
        var source = Source("VardyParty.Linux", "App.cs");

        // Act
        var stop = source.IndexOf("window.StopPlaybackOnClose(", StringComparison.Ordinal);
        var release = source.IndexOf("window.ReleaseVpnOnClose(", StringComparison.Ordinal);

        // Assert
        Assert.True(stop >= 0 && stop < release);
    }

    private static string Source(params string[] path)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var file = Path.Combine([folder.FullName, .. path]);
            if (File.Exists(file))
                return File.ReadAllText(file);
        }

        throw new FileNotFoundException(Path.Combine(path));
    }
}
