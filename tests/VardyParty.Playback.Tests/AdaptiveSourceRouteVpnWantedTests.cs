using AutoFixture;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

public sealed class AdaptiveSourceRouteVpnWantedTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Choose_WhenVpnIsWantedAndNoRouteIsUp_UsesTheManagedClient()
    {
        // Arrange
        bool? routeActive = false;

        // Act
        var decision = AdaptiveSourceRoutePolicy.Choose(routeActive, vpnWanted: true);

        // Assert
        Assert.True(decision.IsManaged);
        Assert.Equal(AdaptiveSourceRoutePolicy.VpnWantedReason, decision.Reason);
    }

    [Fact]
    public void Choose_WhenVpnIsNotWanted_IsTheRouteRuleAlone()
    {
        // Arrange
        bool? routeActive = _fixture.Create<bool>();

        // Act
        var decision = AdaptiveSourceRoutePolicy.Choose(routeActive, vpnWanted: false);

        // Assert
        Assert.Equal(AdaptiveSourceRoutePolicy.Choose(routeActive), decision);
    }
}
