using Xunit;

namespace VardyParty.Streaming.Tests;

public sealed class LocalServicePlayFailureDescribeTests
{
    [Fact]
    public void Describe_WhenTheBodyHasDiagnostics_NamesTheErrorFramesClicksAndFailedHosts()
    {
        // Arrange
        const string body = """
            {"error":"M3U8 not Found in page https://pages.example/watch/1",
             "diagnostics":{
               "frameUrls":["https://pages.example/watch/1","https://embed.example/a","https://embed.example/b"],
               "selectorClicks":[{"clicked":false},{"clicked":true},{"clicked":false}],
               "failedRequestHosts":[
                 {"host":"tokens.example","mediaLike":false,"errors":["net::ERR_FAILED","net::ERR_FAILED"],"pending":0},
                 {"host":"cdn.example","mediaLike":true,"errors":[],"pending":3}]}}
            """;

        // Act
        var described = LocalServicePlayFailure.Describe(body);

        // Assert
        Assert.Equal(
            "M3U8 not Found in page https://pages.example/watch/1; frames=3; clicked=1/3; "
            + "failed hosts: tokens.example [net::ERR_FAILED] | cdn.example media [3 pending]",
            described);
    }

    [Fact]
    public void Describe_WhenTheBodyHasOnlyAnError_ReturnsTheError()
    {
        // Arrange
        const string body = """{"error":"M3U8 not Found"}""";

        // Act
        var described = LocalServicePlayFailure.Describe(body);

        // Assert
        Assert.Equal("M3U8 not Found", described);
    }

    [Theory]
    [InlineData(null, "(empty body)")]
    [InlineData("  ", "(empty body)")]
    [InlineData("<html>sign in to the network</html>", "<html>sign in to the network</html>")]
    public void Describe_WhenTheBodyIsEmptyOrNotJson_ReturnsItPlainly(string? body, string expected)
    {
        // Arrange

        // Act
        var described = LocalServicePlayFailure.Describe(body);

        // Assert
        Assert.Equal(expected, described);
    }

    [Fact]
    public void Describe_NeverChangesTheCdnUnreachableVerdict()
    {
        // Arrange
        const string body = """{"error":"M3U8 not Found","diagnostics":{"failedRequestHosts":[{"host":"tokens.example","mediaLike":false,"errors":["net::ERR_FAILED"]}]}}""";

        // Act
        var unreachable = LocalServicePlayFailure.IsCdnUnreachable(404, body);
        _ = LocalServicePlayFailure.Describe(body);

        // Assert
        Assert.False(unreachable);
    }
}
