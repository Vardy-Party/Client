using Xunit;

namespace VardyParty.Streaming.Tests;

public sealed class V2PageUrlTests
{
    [Theory]
    [InlineData("v2", "mp")]
    [InlineData("v2", null)]
    [InlineData(null, "mp")]
    public void IsV2_WhenCatalogSaysV2(string? strategy, string? source) =>
        Assert.True(V2PageUrl.IsV2(strategy, source));

    [Theory]
    [InlineData("v1", "fb")]
    [InlineData("", "fb")]
    [InlineData(null, null)]
    public void IsV2_FalseForV1(string? strategy, string? source) =>
        Assert.False(V2PageUrl.IsV2(strategy, source));

    [Fact]
    public void UseV2Endpoint_RequiresCapabilityAndV2Catalog()
    {
        Assert.True(V2PageUrl.UseV2Endpoint("v2", "mp", ["play.stream", "mp.chrome"]));
        Assert.False(V2PageUrl.UseV2Endpoint("v2", "mp", ["play.stream"]));
        Assert.False(V2PageUrl.UseV2Endpoint("v1", "fb", ["mp.chrome"]));
    }

    [Theory]
    [InlineData("v2.chrome")]
    [InlineData("V2.CHROME")]
    [InlineData("mp.chrome")]
    public void UseV2Endpoint_AcceptsCurrentAndLegacyChromeCapability(string capability)
    {
        // Arrange
        string[] capabilities = ["play.stream", capability];

        // Act
        var useV2 = V2PageUrl.UseV2Endpoint("v2", "mp", capabilities);

        // Assert
        Assert.True(useV2);
    }

    [Theory]
    [InlineData(new[] { "play.stream", "v2.chrome" }, "/v2")]
    [InlineData(new[] { "play.stream", "mp.chrome" }, "/mp")]
    [InlineData(new[] { "v2.chrome", "mp.chrome" }, "/v2")]
    [InlineData(new[] { "play.stream", "V2.CHROME" }, "/v2")]
    [InlineData(new[] { "play.stream", "MP.CHROME" }, "/mp")]
    public void EndpointPath_FollowsAdvertisedCapability(string[] capabilities, string expected)
    {
        // Arrange - the capability list as /health reported it (any letter case)

        // Act
        var path = V2PageUrl.EndpointPath(capabilities);

        // Assert
        Assert.Equal(expected, path);
    }

    [Fact]
    public void EndpointPath_NullOrEmptyCapabilities_FallsBackToLegacyMp()
    {
        // Arrange - no /health answer yet (null), or the service advertised nothing (empty)
        string[] none = [];

        // Act
        var whenNull = V2PageUrl.EndpointPath(null);
        var whenEmpty = V2PageUrl.EndpointPath(none);

        // Assert
        Assert.Equal("/mp", whenNull);
        Assert.Equal("/mp", whenEmpty);
    }
}
