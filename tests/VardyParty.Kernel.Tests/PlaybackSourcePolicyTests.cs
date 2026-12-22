using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Kernel.Tests;

public sealed class PlaybackSourcePolicyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void RequiresManagedHttp_WhenVpnIsWantedOrDohIsOn(bool wantsVpn, bool doh, bool expected)
    {
        // Arrange
        // (inline data)

        // Act
        var managed = PlaybackSourcePolicy.RequiresManagedHttp(wantsVpn, doh);

        // Assert
        Assert.Equal(expected, managed);
    }

    [Fact]
    public void AllowsPlatformFallback_IsTheOppositeOfTheVpnWish()
    {
        // Arrange
        var wantsVpn = _fixture.Create<bool>();

        // Act
        var allowed = PlaybackSourcePolicy.AllowsPlatformFallback(wantsVpn);

        // Assert
        Assert.Equal(!wantsVpn, allowed);
    }
}
