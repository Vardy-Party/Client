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

    [Theory]
    [InlineData(
        "Local service unavailable. Ensure VardyParty Local Service is running on your LAN.",
        "Ensure VardyParty Local Service is running on your LAN.")]
    [InlineData("The local-service certificate changed.", "The local-service certificate changed.")]
    public void ARefusedPick_SaysTheServiceIsUnavailableOnce(string warning, string reason)
    {
        // Arrange
        // (inline data)

        // Act
        var line = StreamResolutionOutcomeUx.PickRefused(warning);

        // Assert
        Assert.Equal($"{StreamResolutionOutcomeUx.PickRefusedMessage} {reason}", line);
        Assert.True(StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(line));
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
