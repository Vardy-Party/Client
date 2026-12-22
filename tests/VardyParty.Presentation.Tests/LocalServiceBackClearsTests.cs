using AutoFixture;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class LocalServiceBackClearsTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(StreamResolutionOutcomeUx.PickRefusedMessage)]
    [InlineData(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage)]
    public void AnErrorAboutTheServiceBeingAway_ClearsWhenItIsBack(string error)
    {
        // Arrange
        // (inline data)

        // Act
        var clears = StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(error);

        // Assert
        Assert.True(clears);
    }

    [Fact]
    public void ARefusedPickNamingItsReason_ClearsWhenTheServiceIsBack()
    {
        // Arrange
        var error = $"{StreamResolutionOutcomeUx.PickRefusedMessage} {_fixture.Create<string>()}";

        // Act
        var clears = StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(error);

        // Assert
        Assert.True(clears);
    }

    [Fact]
    public void AnyOtherError_Stays()
    {
        // Arrange
        var error = _fixture.Create<string>();

        // Act
        var clears = StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(error);

        // Assert
        Assert.False(clears);
    }
}
