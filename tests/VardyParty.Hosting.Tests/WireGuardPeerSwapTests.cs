using System.Linq;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

public sealed class WireGuardPeerSwapTests
{
    [Theory]
    [InlineData(HereAddress + ":51820", ThereAddress + ":51820")]
    [InlineData("zz-aaa-wg-001.relays.mullvad.net:53", "zz-bbb-wg-002.relays.mullvad.net:53")]
    [InlineData("[2001:db8::71]:51820", "[2001:db8::72]:51820")]
    public void Move_ChangesOnlyThePeerKeyAndAddress_InTheFormTheProfileUses(string from, string to)
    {
        // Arrange
        var conf = Conf(endpoint: from);

        // Act
        var moved = WireGuardPeerSwap.Move(conf, Relays, ThereName);

        // Assert
        Assert.Equal(Conf(ThereKey, to), moved);
    }

    [Fact]
    public void Move_KeepsWindowsLineEndings()
    {
        // Arrange
        var conf = Conf().Replace("\n", "\r\n");

        // Act
        var moved = WireGuardPeerSwap.Move(conf, Relays, ThereName);

        // Assert
        Assert.Equal(Moved.Replace("\n", "\r\n"), moved);
    }

    [Theory]
    [InlineData("zz-ccc-wg-009")]
    [InlineData(HereName)]
    [InlineData("")]
    [InlineData(null)]
    public void Move_ToAnUnknownMissingOrCurrentServer_ChangesNothing(string? server)
    {
        // Arrange
        var conf = Conf();

        // Act
        var moved = WireGuardPeerSwap.Move(conf, Relays, server);

        // Assert
        Assert.Null(moved);
    }

    [Fact]
    public void Move_ToAnInactiveServer_ChangesNothing()
    {
        // Arrange
        var relays = Relays.Select(r => r.Hostname == ThereName ? r with { Active = false } : r).ToArray();

        // Act
        var moved = WireGuardPeerSwap.Move(Conf(), relays, ThereName);

        // Assert
        Assert.Null(moved);
    }

    [Theory]
    [InlineData(9, "198.51.100.9:51820")] // another provider
    [InlineData(2, "192.0.2.72:3001")] // multihop: one relay's key, another's address
    public void Move_OnAProfileThatIsNotAPlainProviderProfile_ChangesNothing(byte key, string endpoint)
    {
        // Arrange
        var conf = Conf(Key(key), endpoint);

        // Act
        var moved = WireGuardPeerSwap.Move(conf, Relays, ThereName);

        // Assert
        Assert.Null(moved);
    }
}
