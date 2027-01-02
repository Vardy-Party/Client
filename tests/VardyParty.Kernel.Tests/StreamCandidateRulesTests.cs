using AutoFixture;
using VardyParty.Kernel;
using Xunit;
using VardyParty.TestSupport;

namespace VardyParty.Kernel.Tests;

public class StreamCandidateRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void ShouldSkipCountdown_SkipsPlayableProbe()
    {
        // Arrange
        const bool countdown = true;
        const bool playable = false;

        // Act
        var skipCountdown = StreamCandidateRules.ShouldSkipCountdown(countdown);
        var keepPlayable = StreamCandidateRules.ShouldSkipCountdown(playable);

        // Assert
        Assert.True(skipCountdown);
        Assert.False(keepPlayable);
    }

    [Fact]
    public void ShouldAcceptFreshM3U8_WhenUrlRotated_ReturnsTrue()
    {
        // Arrange
        var failedCachedUrl = _fixture.Create<string>();
        var freshUrl = _fixture.Create<string>();

        // Act
        var shouldAccept = StreamCandidateRules.ShouldAcceptFreshM3U8(failedCachedUrl, freshUrl);

        // Assert
        Assert.True(shouldAccept);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void ShouldRetryCachedLink_OnlyRefusesATriedRowTheSessionHasLeft(bool movedOn, bool tried, bool retry)
    {
        // Arrange
        var (sessionMovedOn, rowTried) = (movedOn, tried);

        // Act
        var result = StreamCandidateRules.ShouldRetryCachedLink(sessionMovedOn, rowTried);

        // Assert
        Assert.Equal(retry, result);
    }
}
