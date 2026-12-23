using System;
using System.IO;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>
/// Client#314: the heads cannot be loaded here, so their sources are read. Each desktop head releases the VPN
/// when its window closes; Android must not, because its process outlives the activity that would close it.
/// </summary>
public sealed class VpnCloseWiringTests
{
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

    [Theory]
    [InlineData("VardyParty.Linux", "App.cs")]
    [InlineData("VardyParty", "App.xaml.cs")]
    public void TheDesktopHead_ReleasesTheVpnWhenItsWindowCloses(string head, string file)
    {
        // Arrange
        var source = Source(head, file);

        // Act
        var wired = source.Contains("window.ReleaseVpnOnClose(", StringComparison.Ordinal);

        // Assert
        Assert.True(wired);
    }

    [Fact]
    public void TheMauiHead_ReleasesOnCloseOnWindowsOnly()
    {
        // Arrange
        var source = Source("VardyParty", "App.xaml.cs").Replace("\r\n", "\n");

        // Act
        var guarded = source.Contains("#if WINDOWS\n                window.ReleaseVpnOnClose(", StringComparison.Ordinal);

        // Assert
        Assert.True(guarded);
    }
}
