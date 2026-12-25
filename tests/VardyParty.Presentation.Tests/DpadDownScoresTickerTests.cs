using System;
using System.IO;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>D-pad Down on the TV player: the menu wins over the scores ticker.</summary>
public class DpadDownScoresTickerTests
{
    [Fact]
    public void WithNoMenu_DownBelongsToTheTicker()
    {
        // Arrange
        var sut = new PlaybackChromePresenter();

        // Act
        sut.ToggleScores();

        // Assert
        Assert.True(sut.IsDpadDownFreeForScores);
    }

    [Fact]
    public void WithTheTickerShowing_DownStaysWithTheMenuThroughToTheReportReasons()
    {
        // Arrange
        var sut = new PlaybackChromePresenter();
        sut.ToggleScores();

        // Act
        sut.ToggleMenu();
        var inMenu = sut.IsDpadDownFreeForScores;
        sut.ToggleReportReasons();
        var inReasons = sut.IsDpadDownFreeForScores;
        sut.TryDismissLayer();
        sut.TryDismissLayer();

        // Assert
        Assert.False(inMenu);
        Assert.False(inReasons);
        Assert.True(sut.IsDpadDownFreeForScores);
        Assert.True(sut.IsScoresVisible);
    }

    [Fact]
    public void TheAndroidPlayer_AsksBeforeTakingDownForTheTicker()
    {
        // Arrange
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;

        // Act
        var source = File.ReadAllText(
            Path.Combine(root!.FullName, "VardyParty", "Platforms", "Android", "NativeVideoActivity.Keys.cs"));

        // Assert
        Assert.Contains("_isScoresTickerVisible && EnsureChrome().IsDpadDownFreeForScores", source);
    }

    [Fact]
    public void TheAndroidTicker_CannotTakeFocusFromTheMenu()
    {
        // Arrange
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;

        // Act
        var source = File.ReadAllText(
            Path.Combine(root!.FullName, "VardyParty", "Platforms", "Android", "NativeVideoActivity.cs"));

        // Assert
        Assert.Contains("_scoresTickerContainer.Focusable = false;", source);
    }
}
