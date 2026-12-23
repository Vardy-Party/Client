using System;
using System.IO;
using Xunit;

namespace VardyParty.Linux.Tests;

/// <summary>Client#301: the Linux head cannot be loaded by a test, so its source is read.</summary>
public class LinuxVpnProfileChooserWiringTests
{
    [Fact]
    public void TheDialog_ChoosesFilesThroughTheTestedStep()
    {
        // Arrange
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent;
        }

        var source = File.ReadAllText(Path.Combine(folder!.FullName, "VardyParty.Linux", "Services", "LinuxVpnProfileInput.cs"));

        // Act
        var wired = source.Contains("LinuxVpnProfileChooser.ChooseAsync(box, note, _validator", StringComparison.Ordinal);

        // Assert
        Assert.True(wired);
    }
}
