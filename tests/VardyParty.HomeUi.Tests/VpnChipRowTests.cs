using Microsoft.Maui;
using Microsoft.Maui.Controls;
using System;
using System.IO;
using System.Text.RegularExpressions;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#380: on a narrow phone the VPN item has its own row beneath the title.</summary>
public sealed class VpnChipRowTests
{
    private static HomeLayoutState At(double width, double height, bool isTelevision = false)
    {
        var layout = new HomeLayoutState();
        layout.Apply(HomeLayoutClassifier.Classify(width, height, isTelevision));
        return layout;
    }

    [Fact]
    public void OnANarrowPhone_TheChipHasTheRowBeneathAcrossTheHeader_AndWraps()
    {
        // Arrange
        var width = 360;

        // Act
        var layout = At(width, 780);

        // Assert
        Assert.True(layout.VpnChipOnOwnRow);
        Assert.Equal((1, 0, 4), (layout.VpnChipRow, layout.VpnChipColumn, layout.VpnChipColumnSpan));
        Assert.Equal(-1, layout.VpnChipMaxLines);
        Assert.Equal(LineBreakMode.WordWrap, layout.VpnChipLineBreakMode);
    }

    [Theory]
    [InlineData(780, 360, false)]
    [InlineData(1280, 720, false)]
    [InlineData(1920, 1080, true)]
    public void OnAWideScreen_TheChipStaysBesideTheMenuOnOneLine(double width, double height, bool isTelevision)
    {
        // Arrange
        var expected = (0, 2, 1);

        // Act
        var layout = At(width, height, isTelevision);

        // Assert
        Assert.False(layout.VpnChipOnOwnRow);
        Assert.Equal(expected, (layout.VpnChipRow, layout.VpnChipColumn, layout.VpnChipColumnSpan));
        Assert.Equal(1, layout.VpnChipMaxLines);
        Assert.Equal(LineBreakMode.TailTruncation, layout.VpnChipLineBreakMode);
    }

    [Theory]
    [InlineData(360, 780, 0, 8, 0)]
    [InlineData(1280, 720, 0, 0, 18)]
    public void TheChipsSpacingAndSide_FollowItsRow(double width, double height, double left, double top, double right)
    {
        // Arrange
        var narrow = top > 0;

        // Act
        var layout = At(width, height);

        // Assert
        Assert.Equal(new Thickness(left, top, right, 0), layout.VpnChipMargin);
        Assert.Equal(narrow ? LayoutOptions.Start : LayoutOptions.End, layout.VpnChipHorizontalOptions);
    }

    [Fact]
    public void RotatingThePhone_MovesTheChipBothWays_AndTellsTheView()
    {
        // Arrange
        var layout = At(360, 780);
        var changed = new System.Collections.Generic.List<string?>();
        layout.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // Act
        layout.Apply(HomeLayoutClassifier.Classify(780, 360, isTelevision: false));
        var landscapeRow = layout.VpnChipRow;
        layout.Apply(HomeLayoutClassifier.Classify(360, 780, isTelevision: false));

        // Assert
        Assert.Equal(0, landscapeRow);
        Assert.Equal(1, layout.VpnChipRow);
        Assert.Contains(nameof(HomeLayoutState.VpnChipRow), changed);
        Assert.Contains(nameof(HomeLayoutState.VpnChipMaxLines), changed);
    }

    [Fact]
    public void TheChipInTheView_TakesItsCellFromTheLayout()
    {
        // Arrange
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.HomeUi", "Views", "HomeView.xaml")))
        {
            dir = dir.Parent;
        }

        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "VardyParty.HomeUi", "Views", "HomeView.xaml"));

        // Act
        var chip = Regex.Match(xaml, "<Border x:Name=\"VpnChip\"[^>]*>", RegexOptions.Singleline).Value;

        // Assert
        Assert.Contains("Grid.Row=\"{Binding Layout.VpnChipRow}\"", chip, StringComparison.Ordinal);
        Assert.Contains("Grid.Column=\"{Binding Layout.VpnChipColumn}\"", chip, StringComparison.Ordinal);
        Assert.Contains("Grid.ColumnSpan=\"{Binding Layout.VpnChipColumnSpan}\"", chip, StringComparison.Ordinal);
        Assert.Contains("HorizontalOptions=\"{Binding Layout.VpnChipHorizontalOptions}\"", chip, StringComparison.Ordinal);
        Assert.Contains("Margin=\"{Binding Layout.VpnChipMargin}\"", chip, StringComparison.Ordinal);
    }
}
