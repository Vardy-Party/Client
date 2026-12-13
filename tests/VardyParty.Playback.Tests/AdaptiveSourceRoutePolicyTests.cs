using System.Linq;
using VardyParty.Playback;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>The rule: while the VPN carries playback, the engine's own fetches use the managed client.</summary>
public class AdaptiveSourceRoutePolicyTests
{
    [Fact]
    public void Choose_WhenTheVpnRoutesPlayback_UsesTheManagedClient()
    {
        // Arrange

        // Act
        var decision = AdaptiveSourceRoutePolicy.Choose(true);

        // Assert
        Assert.Equal(AdaptiveSourceRoute.ManagedClient, decision.Route);
        Assert.True(decision.IsManaged);
        Assert.Equal(AdaptiveSourceRoutePolicy.VpnActiveReason, decision.Reason);
    }

    [Fact]
    public void Choose_WhenTheVpnIsOffOrNotConnected_KeepsTheEngineStack()
    {
        // Arrange

        // Act
        var decision = AdaptiveSourceRoutePolicy.Choose(false);

        // Assert
        Assert.Equal(AdaptiveSourceRoute.EngineStack, decision.Route);
        Assert.False(decision.IsManaged);
        Assert.Equal(AdaptiveSourceRoutePolicy.VpnOffReason, decision.Reason);
    }

    [Fact]
    public void Choose_WhenThereIsNoVpnTransportAtAll_KeepsTheEngineStack()
    {
        // Arrange

        // Act
        var decision = AdaptiveSourceRoutePolicy.Choose(null);

        // Assert
        Assert.Equal(AdaptiveSourceRoute.EngineStack, decision.Route);
        Assert.Equal(AdaptiveSourceRoutePolicy.NoVpnTransportReason, decision.Reason);
    }

    [Fact]
    public void Reasons_AreDistinct_SoTheLogSaysWhy()
    {
        // Arrange

        // Act
        var reasons = new[] { true, false, (bool?)null }.Select(v => AdaptiveSourceRoutePolicy.Choose(v).Reason).ToList();

        // Assert
        Assert.Equal(3, reasons.Distinct().Count());
    }
}
