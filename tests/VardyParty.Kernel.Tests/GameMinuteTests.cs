using AutoFixture;
using VardyParty.Kernel;
using Xunit;
using VardyParty.TestSupport;

namespace VardyParty.Kernel.Tests;

public class GameMinuteTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData("45+2'", 4502)]
    [InlineData("90+7'", 9007)]
    [InlineData("12'", 12)]
    public void MinuteFromStatus_ParsesEncoded(string status, int expected)
    {
        // Arrange
        var g = _fixture.Build<Game>()
            .With(game => game.StatusText, status)
            .Create();
        var minuteProperty = typeof(Game).GetProperty("MinuteFromStatus", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        // Act
        var minuteFromStatus = minuteProperty.GetValue(g);

        // Assert
        Assert.Equal(expected, minuteFromStatus);
    }

    [Fact]
    public void DisplayStatusText_FormatsEncodedProperly()
    {
        // Arrange
        var g = _fixture.Build<Game>()
            .With(game => game.IsInProgress, true)
            .With(game => game.IsFinished, false)
            .With(game => game.IsHalfTime, false)
            .With(game => game.StatusText, string.Empty)
            .With(game => game.Minute, 9004)
            .Create();

        // Act
        var display = g.DisplayStatusText();

        // Assert
        Assert.Equal("90+4'", display);
    }

    [Fact]
    public void LiveMinuteForOrdering_SortsCorrectly()
    {
        // Arrange
        var g1 = _fixture.Build<Game>()
            .With(game => game.IsInProgress, true)
            .With(game => game.IsFinished, false)
            .With(game => game.IsHalfTime, false)
            .With(game => game.Minute, 9004)
            .Create();
        var g2 = _fixture.Build<Game>()
            .With(game => game.IsInProgress, true)
            .With(game => game.IsFinished, false)
            .With(game => game.IsHalfTime, false)
            .With(game => game.Minute, 70)
            .Create();

        // Act
        var laterThanEarlier = g1.LiveMinuteForOrdering > g2.LiveMinuteForOrdering;

        // Assert
        Assert.True(laterThanEarlier);
    }

    [Theory]
    [InlineData(34, null, "34'")]
    [InlineData(4502, null, "45+2'")]
    [InlineData(9003, null, "90+3'")]
    [InlineData(4500, null, "45+0'")]
    [InlineData(null, "34'", "34'")]
    [InlineData(null, "45+2'", "45+2'")]
    [InlineData(null, "90+3", "90+3'")]
    [InlineData(0, null, null)]
    [InlineData(null, null, null)]
    [InlineData(null, "HT", null)]
    [InlineData(null, "Live", null)]
    [InlineData(null, "0'", null)]
    [InlineData(-3, "FT", null)]
    [InlineData(0, "34'", "34'")]
    [InlineData(null, "2nd Half", null)]
    [InlineData(null, "Kick-off 19:45", null)]
    [InlineData(null, "Half 2", null)]
    [InlineData(null, "Extra time 98'", null)]
    [InlineData(null, "1234'", null)]
    [InlineData(null, "٣٤'", null)]
    public void MinuteLabel_IsTheChipMinute_OrNullWhenUnknown(int? minute, string? status, string? expected)
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.Minute, minute)
            .With(g => g.StatusText, status ?? string.Empty)
            .Create();

        // Act
        var label = game.MinuteLabel;

        // Assert
        Assert.Equal(expected, label);
    }
}
