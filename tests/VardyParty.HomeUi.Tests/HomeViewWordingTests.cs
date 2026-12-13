using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>User-facing wording in the home view (Jon, 6 Dec 2026: it is "local-service", never "local device").</summary>
public sealed class HomeViewWordingTests
{
    private static string HomeViewXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "VardyParty.HomeUi", "Views", "HomeView.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("HomeView.xaml not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    [Trait("Protocol", "CLI-UI-01")]
    public void GuestComputeSwitch_SaysLocalService()
    {
        // Arrange
        var expected = "Text=\"Use another user's local-service\"";

        // Act
        var xaml = HomeViewXaml();

        // Assert
        Assert.Contains(expected, xaml, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "CLI-UI-01")]
    public void NoLabel_SaysLocalDevice_OrNamesTheVpnProvider()
    {
        // Arrange
        // Act
        var texts = Regex.Matches(HomeViewXaml(), "Text=\"([^\"{]*)\"").Select(m => m.Groups[1].Value).ToList();

        // Assert
        Assert.NotEmpty(texts);
        Assert.DoesNotContain(texts, t => t.Contains("local device", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Contains("mullvad", StringComparison.OrdinalIgnoreCase));
    }
}
