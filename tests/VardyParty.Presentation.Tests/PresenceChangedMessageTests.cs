using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>Client#455: the "changed" message (API#139).</summary>
public sealed class PresenceChangedMessageTests
{
    [Fact]
    public void Parse_ReadsEveryKind_As64Bit_UnknownOnesToo()
    {
        // Arrange
        const string text = """{"t":"changed","versions":{"teamAliases":1798500000000,"somethingNewer":7,"bad":"x"}}""";

        // Act
        var message = Assert.IsType<PresenceChangedMessage>(PresenceProtocol.Parse(text));

        // Assert
        Assert.Equal(2, message.Versions.Count);
        Assert.Equal(1798500000000, message.Versions["teamAliases"]);
        Assert.Equal(7, message.Versions["somethingNewer"]);
    }

    [Theory]
    [InlineData("""{"t":"changed"}""")]
    [InlineData("""{"t":"changed","versions":[1]}""")]
    public void Parse_WithoutVersions_IsNothing(string text)
    {
        // Arrange
        var message = text;

        // Act
        var parsed = PresenceProtocol.Parse(message);

        // Assert
        Assert.Null(parsed);
    }

    [Fact]
    public void Receive_AChange_IsRaised()
    {
        // Arrange
        using var sut = new PresenceSession();
        long? heard = null;
        sut.ServerChanged += versions => heard = versions["teamAliases"];

        // Act
        sut.Receive(PresenceProtocol.Parse("""{"t":"changed","versions":{"teamAliases":20}}"""));

        // Assert
        Assert.Equal(20, heard);
    }
}
