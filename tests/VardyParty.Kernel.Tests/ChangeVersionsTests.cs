using System.Net;
using System.Net.Http;
using Xunit;

namespace VardyParty.Kernel.Tests;

public sealed class ChangeVersionsTests
{
    [Fact]
    public void Report_ReadsEveryKindOfTheHeader_As64Bit()
    {
        // Arrange
        var sut = new ChangeVersions();

        // Act
        sut.Report(ChangeVersions.Read(Response("teamAliases=1798500000000, leagueAliases=1798400000000,ignoredLeagues=1798300000000")));

        // Assert
        Assert.Equal(1798500000000, sut.Reported(ChangeVersions.TeamAliases));
        Assert.Equal(1798400000000, sut.Reported(ChangeVersions.LeagueAliases));
        Assert.Equal(1798300000000, sut.Reported(ChangeVersions.IgnoredLeagues));
        Assert.Equal(0, sut.Reported(ChangeVersions.VpnBestServer));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("teamAliases=19")] // an older copy
    [InlineData("teamAliases")]
    [InlineData("teamAliases=soon")]
    [InlineData("=5")]
    public void Report_AMissingOlderOrUnreadableValue_ChangesNothing(string? header)
    {
        // Arrange
        var sut = new ChangeVersions();
        sut.Report(ChangeVersions.Read(Response("teamAliases=20")));

        // Act
        sut.Report(ChangeVersions.Read(Response(header)));

        // Assert
        Assert.Equal(20, sut.Reported(ChangeVersions.TeamAliases));
    }

    private static HttpResponseMessage Response(string? header)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (header is not null)
        {
            response.Headers.TryAddWithoutValidation(ChangeVersions.HeaderName, header);
        }

        return response;
    }
}
