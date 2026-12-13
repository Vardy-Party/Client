using Xunit;

namespace VardyParty.Kernel.Tests;

public sealed class LogRedactionTests
{
    [Fact]
    public void RedactUrls_WhenTheTextQuotesAUrl_KeepsOnlySchemeAndHost()
    {
        // Arrange
        const string text = "Failed https://cdn.example/live/seg1.ts?token=SECRETVALUE#frag and gave up";

        // Act
        var redacted = LogRedaction.RedactUrls(text);

        // Assert
        Assert.Equal("Failed https://cdn.example/... and gave up", redacted);
    }

    [Fact]
    public void RedactUrls_WhenTheUrlCarriesUserInfoAndAPort_DropsTheUserInfoAndKeepsThePort()
    {
        // Arrange
        const string text = "refused http://user:SECRETVALUE@streams.example:8443/a/b.m3u8";

        // Act
        var redacted = LogRedaction.RedactUrls(text);

        // Assert
        Assert.Equal("refused http://streams.example:8443/...", redacted);
    }

    [Fact]
    public void RedactUrls_WhenTheTextHasSeveralUrls_RedactsEachOne()
    {
        // Arrange
        const string text = "a https://one.example/x?t=SECRETVALUE b https://two.example/y?t=SECRETVALUE";

        // Act
        var redacted = LogRedaction.RedactUrls(text);

        // Assert
        Assert.Equal("a https://one.example/... b https://two.example/...", redacted);
    }

    [Fact]
    public void RedactUrls_WhenTheTextIsLong_CutsItToTheMaximumLength()
    {
        // Arrange
        var text = new string('x', LogRedaction.MaxLength + 50);

        // Act
        var redacted = LogRedaction.RedactUrls(text);

        // Assert
        Assert.Equal(LogRedaction.MaxLength, redacted!.Length);
    }

    [Fact]
    public void RedactUrls_WhenTheTextIsNull_ReturnsNull()
    {
        // Arrange
        string? text = null;

        // Act
        var redacted = LogRedaction.RedactUrls(text);

        // Assert
        Assert.Null(redacted);
    }
}
