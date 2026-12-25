using System;
using System.IO;
using VardyParty.HomeUi.Views;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// An open TV menu swallows direction keys that no menu item took, so focus can never move
/// behind the scrim. When focus has left the menu that same key must bring it back, or the
/// only key that does anything is Back.
/// </summary>
public class TvMenuTrapRecoveryTests
{
    [Theory]
    [InlineData(2, 4, 2)]
    [InlineData(9, 4, 3)]
    [InlineData(-1, 4, 0)]
    [InlineData(0, 0, -1)]
    public void RecoveryIndex_StaysNearTheLostItem(int lastIndex, int count, int expected)
    {
        // Arrange
        var items = count;

        // Act
        var index = TvMenuFocusMemory.RecoveryIndex(lastIndex, items);

        // Assert
        Assert.Equal(expected, index);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Rule_OkWithFocusBehindAnOpenMenu_IsNotPassedToWhatIsBehindIt(bool header, bool rows)
    {
        // Arrange
        const bool menuOpen = true;

        // Act
        var decision = TvDpadActivityRouting.Decide(
            isTelevision: true, isDirectionKey: false, menuTrapOpen: menuOpen,
            focusIsHeader: header, focusInsideRows: rows, isSelectKey: true);

        // Assert
        Assert.Equal(TvDpadActivityRouting.Decision.SealMenuTrap, decision);
    }

    [Fact]
    public void Decide_OkOnAMenuItem_IsLeftToTheItem()
    {
        // Arrange
        const bool menuOpen = true;

        // Act
        var decision = TvDpadActivityRouting.Decide(
            isTelevision: true, isDirectionKey: false, menuTrapOpen: menuOpen,
            focusIsHeader: false, focusInsideRows: false, isSelectKey: true);

        // Assert
        Assert.Equal(TvDpadActivityRouting.Decision.NotHandled, decision);
    }

    [Fact]
    public void TheTvHost_TakesFocusBackWheneverItSealsAKey()
    {
        // Arrange - the Android glue cannot run here, so read it.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        var views = Path.Combine(root!.FullName, "VardyParty.HomeUi", "Views");

        // Act
        var router = File.ReadAllText(Path.Combine(views, "TvDpadFocusRouter.cs"));
        var view = File.ReadAllText(Path.Combine(views, "HomeView.Tv.cs"));

        // Assert
        Assert.Equal(2, router.Split("ReclaimMenuFocus?.Invoke();").Length - 1);
        Assert.Contains("TvDpadFocusRouter.ReclaimMenuFocus = ReclaimMenuFocus;", view);
        Assert.Contains("TvDpadFocusRouter.ReclaimMenuFocus = null;", view);
    }
}
