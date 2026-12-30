using AutoFixture;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

public class SweepAnswerNameTests
{
    private const string Page = "https://pages.example.test/match";
    private const string Named = "English - Channel North";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private StreamModel Row(string channel, string chip) => _fixture.Build<StreamModel>()
        .With(s => s.Url, Page)
        .With(s => s.Channel, channel)
        .With(s => s.PlayerStream, chip)
        .With(s => s.ResolutionStrategy, "v2")
        .With(s => s.StreamStatus, string.Empty)
        .Create();

    [Theory]
    [InlineData("", Named)]
    [InlineData("English - Channel South", "English - Channel South")]
    public void AnAnswerTakesTheCatalogName_OnlyWhenItNamesNoChip(string chip, string expected)
    {
        // Arrange
        var answered = Row(chip, chip);

        // Act
        LivePageRefreshPolicy.RestoreCatalogName(answered, [Row(Named, string.Empty)]);

        // Assert
        Assert.Equal(expected, answered.Channel);
    }
}
