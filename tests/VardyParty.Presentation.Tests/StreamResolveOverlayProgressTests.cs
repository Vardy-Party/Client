using VardyParty.Kernel;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class StreamResolveOverlayProgressTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 10, 0)]
    [InlineData(5, 10, 0.5)]
    [InlineData(10, 10, 1)]
    [InlineData(12, 10, 1)]
    public void Fraction_ClampsToUnitInterval(int tested, int total, double expected)
    {
        Assert.Equal(expected, StreamResolveOverlayProgress.Fraction(tested, total));
    }

    [Fact]
    public void IsIndeterminate_WhileTotalUnknown()
    {
        Assert.True(StreamResolveOverlayProgress.IsIndeterminate(0, noHealthyFound: false));
    }

    [Fact]
    public void IsIndeterminate_StopsOnceTotalIsKnown()
    {
        Assert.False(StreamResolveOverlayProgress.IsIndeterminate(4, noHealthyFound: false));
    }

    [Fact]
    public void IsIndeterminate_StopsOnNoHealthyDeadEnd()
    {
        Assert.False(StreamResolveOverlayProgress.IsIndeterminate(0, noHealthyFound: true));
    }

    [Fact]
    public void FormatCountLabel_WhileIndeterminate_IsEmpty()
    {
        Assert.Equal(
            string.Empty,
            StreamResolveOverlayProgress.FormatCountLabel(
                streamsTested: 0,
                healthyStreams: 0,
                totalStreams: 0,
                indeterminate: true));
    }

    [Fact]
    public void FormatCountLabel_WhenTotalKnown_IncludesTotals()
    {
        Assert.Equal(
            "10 total • 3 tested • 1 healthy",
            StreamResolveOverlayProgress.FormatCountLabel(
                streamsTested: 3,
                healthyStreams: 1,
                totalStreams: 10,
                indeterminate: false));
    }

    [Fact]
    public void FormatCountLabel_WithoutTotal_ShowsTestedHealthyOnly()
    {
        Assert.Equal(
            "2 tested • 0 healthy",
            StreamResolveOverlayProgress.FormatCountLabel(
                streamsTested: 2,
                healthyStreams: 0,
                totalStreams: 0,
                indeterminate: false));
    }

    [Fact]
    public void FormatCountLabel_WhileIndeterminateWithTestedStreams_ShowsTestedHealthyOnly()
    {
        Assert.Equal(
            "2 tested • 0 healthy",
            StreamResolveOverlayProgress.FormatCountLabel(
                streamsTested: 2,
                healthyStreams: 0,
                totalStreams: 0,
                indeterminate: true));
    }

    [Theory]
    [InlineData("No working streams found", true)]
    [InlineData("No streams found", true)]
    [InlineData("No healthy streams found — try again or pick another game", true)]
    [InlineData("Local service unavailable. Ensure VardyParty Local Service is running on your LAN.", true)]
    [InlineData("No working streams found - still checking", false)]
    [InlineData("Searching for streams...", false)]
    [InlineData(null, false)]
    public void IsExhaustedStatus_MatchesOrchestratorCopy(string? status, bool expected)
    {
        Assert.Equal(expected, StreamResolveOverlayProgress.IsExhaustedStatus(status));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Searching for streams", false)]
    [InlineData("Searching for streams...", false)]
    [InlineData("Finding streams", false)]
    [InlineData("Finding streams...", false)]
    [InlineData("Home United v Away City", true)]
    [InlineData("Testing stream 2 of 5", true)]
    public void ShouldShowStatusSubtitle_HidesTitleEcho(string? status, bool expected)
    {
        Assert.Equal(expected, StreamResolveOverlayProgress.ShouldShowStatusSubtitle(status));
    }

    [Fact]
    public void View_WhileWaitingToCheckAgain_StopsTheBarAndCountsDown()
    {
        // Arrange
        var progress = StillChecking(tested: 1, total: 1, nextCheck: 40);

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.Equal("Finding streams...", view.Title);
        Assert.Equal("Nothing yet, checking again in 40s", view.StatusLine);
        Assert.False(view.Spinning);
        Assert.Equal(StreamResolveOverlayProgress.WaitingFraction, view.Fraction);
    }

    [Fact]
    public void View_WhileCheckingAgain_MovesAndKeepsTheHeading()
    {
        // Arrange
        var progress = StillChecking(tested: 1, total: 1, nextCheck: null);

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.Equal("Finding streams...", view.Title);
        Assert.Equal(StreamResolutionProgress.NothingYetStatus, view.StatusLine);
        Assert.True(view.Spinning);
    }

    [Fact]
    public void View_WhenEveryStreamHasHadItsTurnButTheSearchRuns_IsNotAFullBar()
    {
        // Arrange
        var progress = new StreamResolutionProgress
        {
            IsResolving = true,
            Status = "Searching for streams...",
            TotalStreams = 2,
            StreamsTested = 2
        };

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.True(view.Spinning);
    }

    [Fact]
    public void View_WithAKnownTotalAndNothingTestedYet_Spins()
    {
        // Arrange
        var progress = new StreamResolutionProgress
        {
            IsResolving = true,
            Status = "Searching for streams...",
            TotalStreams = 1
        };

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.True(view.Spinning);
    }

    [Theory]
    [InlineData(null, "Local service is starting: its browser is still installing")]
    [InlineData(40, "Local service is starting: its browser is still installing (checking again in 40s)")]
    public void View_WhileCheckingAStartingService_DoesNotSayToTryAgain(int? nextCheck, string expected)
    {
        // Arrange
        var progress = new StreamResolutionProgress
        {
            IsResolving = true,
            StillChecking = true,
            Status = StreamResolutionProgress.ServiceStartingStatus,
            TotalStreams = 1,
            NextCheckInSeconds = nextCheck
        };

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.Equal(expected, view.StatusLine);
    }

    [Theory]
    [InlineData("No working streams found", 1)]
    [InlineData("Local service has not answered yet", 0)]
    [InlineData("Local service unavailable", 0)]
    public void View_OnceTheSearchHasEnded_DoesNotSpin(string status, int total)
    {
        // Arrange
        var progress = new StreamResolutionProgress { Status = status, TotalStreams = total };

        // Act
        var view = StreamResolveOverlayProgress.View(progress);

        // Assert
        Assert.False(view.Spinning);
    }

    private static StreamResolutionProgress StillChecking(int tested, int total, int? nextCheck) => new()
    {
        IsResolving = true,
        Status = StreamResolutionProgress.NothingYetStatus,
        TotalStreams = total,
        StreamsTested = tested,
        StillChecking = true,
        NextCheckInSeconds = nextCheck
    };

    [Fact]
    public void DetailLine_KeepsTheMatchupWhenTheStatusOnlyRepeatsTheTitle()
    {
        Assert.Null(StreamResolveOverlayProgress.DetailLine("Searching for streams..."));
        Assert.Null(StreamResolveOverlayProgress.DetailLine("Finding streams..."));
    }

    [Fact]
    public void DetailLine_ShowsThePairedWaitSoTheSpinnerIsNotABlankTitle()
    {
        const string status = "Using the paired computer. A slow link can take several minutes.";

        Assert.Equal(status, StreamResolveOverlayProgress.DetailLine(status));
    }
}