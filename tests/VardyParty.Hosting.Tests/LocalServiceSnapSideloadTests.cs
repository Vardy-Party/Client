using VardyParty.Hosting;
using Xunit;

namespace VardyParty.Hosting.Tests;

public class LocalServiceSnapSideloadTests
{
    [Fact]
    public void BuildInstallScript_SideloadsWithoutWaitingForClientExit()
    {
        // Arrange
        // Act
        var script = LocalServiceSnapSideload.BuildInstallScript();

        // Assert
        Assert.Contains("trap '' HUP TERM", script, System.StringComparison.Ordinal);
        Assert.Contains("pkexec snap install --dangerous --classic", script, System.StringComparison.Ordinal);
        Assert.Contains("rm -f \"$package\" \"$0\"", script, System.StringComparison.Ordinal);
        Assert.DoesNotContain("kill -0", script, System.StringComparison.Ordinal);
        Assert.DoesNotContain("snap refresh", script, System.StringComparison.Ordinal);
        Assert.DoesNotContain($"snap run {LocalServiceSnapSideload.SnapName}", script, System.StringComparison.Ordinal);
    }
}
