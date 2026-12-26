using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class PresenceMessageTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void MatchKey_UsesTheRawApiNamesLowerCased_NotTheDisplayNames()
    {
        // Arrange
        var game = _fixture.Build<Game>()
            .With(g => g.ApiLeague, "Harbour League")
            .With(g => g.Home, "Northbridge Rovers")
            .With(g => g.Away, "Eastvale Athletic")
            .With(g => g.BBCHome, "Northbridge")
            .Create();

        // Act
        var key = PresenceMatchKey.For(game);

        // Assert
        Assert.Equal("harbour league|northbridge rovers|eastvale athletic", key);
    }

    [Theory]
    [InlineData("", "Eastvale Athletic")]
    [InlineData("Northbridge Rovers", " ")]
    public void MatchKey_WithoutBothTeams_IsNull(string home, string away)
    {
        // Arrange
        var game = _fixture.Build<Game>().With(g => g.Home, home).With(g => g.Away, away).Create();

        // Act
        var key = PresenceMatchKey.For(game);

        // Assert
        Assert.Null(key);
    }

    [Fact]
    public void Roster_KeepsNamesAndViewersWithNoNickname()
    {
        // Arrange
        const string text = """{"t":"roster","matches":{"a|b|c":["Marlowe",null]}}""";

        // Act
        var message = PresenceProtocol.Parse(text);

        // Assert
        var roster = Assert.IsType<PresenceRosterMessage>(message);
        Assert.Equal(["Marlowe", null], roster.Matches["a|b|c"]);
    }

    [Theory]
    [InlineData("join", true)]
    [InlineData("leave", false)]
    public void JoinAndLeave_AreRead(string type, bool joined)
    {
        // Arrange
        var text = $$"""{"t":"{{type}}","match":"a|b|c","nickname":null}""";

        // Act
        var message = PresenceProtocol.Parse(text);

        // Assert
        Assert.Equal(new PresenceChangeMessage(joined, "a|b|c", null), message);
    }

    [Theory]
    [InlineData("pong")]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("""{"t":"something-newer"}""")]
    [InlineData("""{"t":"join"}""")]
    public void AnythingElse_IsIgnored(string text)
    {
        // Arrange
        var input = text;

        // Act
        var message = PresenceProtocol.Parse(input);

        // Assert
        Assert.Null(message);
    }

    [Fact]
    public void Watch_IsTheMessageTheApiReads()
    {
        // Arrange
        const string match = "harbour league|northbridge rovers|eastvale athletic";

        // Act
        var text = PresenceProtocol.Watch(match);

        // Assert
        Assert.Equal($$"""{"t":"watch","match":"{{match}}"}""", text);
    }

    [Fact]
    public void Watchers_ShowTwoNames_ThenHowManyMore()
    {
        // Arrange
        string?[] names = ["Pip", null, null, null];

        // Act
        var line = PresenceWording.Watchers(names);

        // Assert
        Assert.Equal(new WatchersLine("Pip, another viewer", "+2"), line);
    }

    [Fact]
    public void Watchers_WithNobody_IsEmpty()
    {
        // Arrange
        string?[] names = [];

        // Act
        var line = PresenceWording.Watchers(names);

        // Assert
        Assert.True(line.IsEmpty);
    }

    [Theory]
    [InlineData("Pip", true, "Pip joined")]
    [InlineData(null, true, "Another viewer joined")]
    [InlineData("Pip", false, "Pip stopped watching")]
    public void Notice_NamesTheViewer(string? nickname, bool joined, string expected)
    {
        // Arrange
        var name = nickname;

        // Act
        var text = PresenceWording.Notice(joined, name);

        // Assert
        Assert.Equal(expected, text);
    }
}
