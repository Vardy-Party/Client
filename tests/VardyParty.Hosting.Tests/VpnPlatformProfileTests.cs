using System;
using System.Linq;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace VardyParty.Hosting.Tests;

public sealed class VpnPlatformProfileTests
{
    [Theory]
    [Trait("Protocol", "CLI-KEY-01")]
    [Trait("Protocol", "CLI-LIFE-01")]
    [InlineData("android-tv", true, false, true)]
    [InlineData("android", true, true, true)]
    [InlineData("windows", true, true, false)]
    [InlineData("linux", true, true, false)]
    [InlineData("apple", false, false, false)]
    public void EachPlatform_MapsToItsSupplyGate(string name, bool canSupply, bool canPrompt, bool focusKeyed)
    {
        // Arrange
        // Act
        var gate = VpnPlatformProfile.FromName(name)!.ToSupplyGate();

        // Assert
        Assert.Equal(canSupply, gate.CanSupply);
        Assert.Equal(canPrompt, gate.CanPromptForProfile);
        Assert.Equal(focusKeyed, gate.KeepsKeyWhileFocused);
    }

    [Theory]
    [InlineData(" Android-TV ")]
    [InlineData("LINUX")]
    public void FromName_IgnoresCaseAndSpace(string name)
    {
        // Arrange
        // Act
        var profile = VpnPlatformProfile.FromName(name);

        // Assert
        Assert.NotNull(profile);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("toaster")]
    public void FromName_UnknownIsNull(string? name)
    {
        // Arrange
        // Act
        var profile = VpnPlatformProfile.FromName(name);

        // Assert
        Assert.Null(profile);
    }

    [Fact]
    public void OnlyAndroidPlatformsAreFocusKeyed()
    {
        // Arrange
        // Act
        var focusKeyed = VpnPlatformProfile.All.Where(p => p.KeepsKeyWhileFocused).Select(p => p.Name);

        // Assert
        Assert.Equal(["android-tv", "android"], focusKeyed);
    }

    [Fact]
    public void ForCurrentDevice_OnThisDesktopHost_IsTheDesktopProfile()
    {
        // Arrange
        var expected = OperatingSystem.IsWindows() ? VpnPlatformProfile.Windows
            : OperatingSystem.IsMacOS() ? VpnPlatformProfile.Apple
            : VpnPlatformProfile.Linux;

        // Act
        var forDesktop = VpnPlatformProfile.ForCurrentDevice(isTv: false);
        var forTv = VpnPlatformProfile.ForCurrentDevice(isTv: true);

        // Assert
        Assert.Same(expected, forDesktop);
        Assert.Same(expected, forTv);
    }

    [Fact]
    public void AddVpnPlatform_ReplacesAnEarlierGate_AndResolvesLazily()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IVpnSupplyGate>(new FixedVpnSupplyGate(false));
        var asked = 0;

        services.AddVpnPlatform(() =>
        {
            asked++;
            return VpnPlatformProfile.AndroidTv;
        });
        Assert.Equal(0, asked);

        // Act
        using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IVpnSupplyGate>();

        // Assert
        Assert.True(gate.CanSupply);
        Assert.True(gate.KeepsKeyWhileFocused);
        Assert.Same(VpnPlatformProfile.AndroidTv, provider.GetRequiredService<VpnPlatformProfile>());
        Assert.Single(provider.GetServices<IVpnSupplyGate>());
        Assert.Equal(1, asked);
    }
}
