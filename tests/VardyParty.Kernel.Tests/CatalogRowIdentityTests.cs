using AutoFixture;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Kernel.Tests;

public class CatalogRowIdentityTests
{
    private const string Page = "https://pages.example.test/match?id=1";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private StreamModel Row(string url, string chip, string channel) => _fixture.Build<StreamModel>()
        .With(s => s.Url, url)
        .With(s => s.PlayerStream, chip)
        .With(s => s.Channel, channel)
        .With(s => s.StreamStatus, string.Empty)
        .Create();

    [Theory]
    [InlineData(Page, "Channel North", "", true)]
    [InlineData("HTTPS://PAGES.example.test/match?id=1", " channel north ", "", true)]
    [InlineData(Page, "", "Channel North", true)]
    [InlineData("https://pages.example.test/match?id=2", "Channel North", "", false)]
    [InlineData("https://pages.example.test/other", "Channel North", "", false)]
    [InlineData(Page, "Channel South", "Channel North", false)]
    [InlineData("", "Channel North", "", false)]
    public void Same_NeedsThePageAndTheChip(string url, string chip, string channel, bool same)
    {
        // Arrange
        var first = Row(Page, "Channel North", "Badge");

        // Act
        var result = CatalogRowIdentity.Same(first, Row(url, chip, channel));

        // Assert
        Assert.Equal(same, result);
    }
}
