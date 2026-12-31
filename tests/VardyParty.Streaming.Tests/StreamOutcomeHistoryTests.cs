using System;
using System.IO;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Unit rules for the device's own find-streams memory (known working first).</summary>
public class StreamOutcomeHistoryTests
{
    private const string Match = "league-alpha|home united|away city";
    private DateTimeOffset _now = new(2026, 12, 6, 18, 0, 0, TimeSpan.Zero);

    private StreamOutcomeHistory NewSut() => StreamOutcomeHistory.ForTests(() => _now);

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public void WorkedHereRecently_AfterAWorkingVerdictForThisMatch_IsTrueUntilTheWindowEnds()
    {
        // Arrange
        var sut = NewSut();

        // Act
        sut.Record(Match, "https://donno.example/tot-5/k47.php", null, "working");

        // Assert
        Assert.True(sut.WorkedHereRecently(Match, "https://donno.example/tot-5/k47.php", null));
        Assert.False(sut.WorkedHereRecently("league-alpha|other|match", "https://donno.example/tot-5/k47.php", null));
        _now += StreamOutcomeHistory.WorkedHereWindow + TimeSpan.FromMinutes(1);
        Assert.False(sut.WorkedHereRecently(Match, "https://donno.example/tot-5/k47.php", null));
    }

    [Fact]
    public void HostWorkedBefore_IsTrueForAnyPageOnThatHostOnAnotherMatch()
    {
        // Arrange
        var sut = NewSut();

        // Act
        sut.Record("league-beta|a|b", "https://www.dreamsports.example/Totalon11/47.html", null, "working");

        // Assert
        Assert.True(sut.HostWorkedBefore("https://dreamsports.example/other/12.html"));
        Assert.False(sut.HostWorkedBefore("https://never-seen.example/x"));
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public void IsHostDemoted_AfterTwoRecentFailures_AndASuccessClearsIt()
    {
        // Arrange
        var sut = NewSut();
        const string page = "https://deadpages.example/match";

        // Act / Assert
        sut.Record(Match, page, null, "failed");
        Assert.False(sut.IsHostDemoted(page));
        sut.Record(Match, page + "?2", null, "failed");
        Assert.True(sut.IsHostDemoted(page));
        sut.Record(Match, page, null, "working");
        Assert.False(sut.IsHostDemoted(page));
    }

    [Fact]
    [Trait("Protocol", "CLI-FS-01")]
    public void IsHostDemoted_FailuresOlderThanTheWindow_DoNotCount()
    {
        // Arrange
        var sut = NewSut();
        const string page = "https://slowhost.example/match";
        sut.Record(Match, page, null, "failed");
        sut.Record(Match, page, null, "failed");

        // Act
        _now += StreamOutcomeHistory.FailureWindow + TimeSpan.FromMinutes(1);

        // Assert
        Assert.False(sut.IsHostDemoted(page));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("buffering")]
    [InlineData("user-report")]
    [InlineData(null)]
    public void Record_StatusesOtherThanWorkingOrFailed_AreIgnored(string? status)
    {
        // Arrange
        var sut = NewSut();

        // Act
        sut.Record(Match, "https://host.example/a", null, status);
        sut.Record(Match, "https://host.example/a", null, status);

        // Assert
        Assert.False(sut.HostWorkedBefore("https://host.example/a"));
        Assert.False(sut.IsHostDemoted("https://host.example/a"));
    }

    [Fact]
    public void ForFile_KeepsTheHistoryAcrossRestarts()
    {
        // Arrange
        var dir = Path.Combine(Path.GetTempPath(), "vp-outcomes-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "stream-outcomes.tsv");
        try
        {
            var first = StreamOutcomeHistory.ForFile(path);
            first.Record(Match, "https://kept.example/p", "Chip A", "working");
            first.Record(Match, "https://bad.example/p", null, "failed");
            first.Record(Match, "https://bad.example/q", null, "failed");

            // Act
            var second = StreamOutcomeHistory.ForFile(path);

            // Assert
            Assert.True(second.WorkedHereRecently(Match, "https://kept.example/p", "Chip A"));
            Assert.True(second.HostWorkedBefore("https://kept.example/other"));
            Assert.True(second.IsHostDemoted("https://bad.example/p"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ForFile_WhenTheFileIsGarbage_StartsEmpty()
    {
        // Arrange
        var path = Path.Combine(Path.GetTempPath(), "vp-outcomes-" + Guid.NewGuid().ToString("N") + ".tsv");
        File.WriteAllText(path, "not\tvalid\nH\t\tx\ty");
        try
        {
            // Act
            var sut = StreamOutcomeHistory.ForFile(path);

            // Assert
            Assert.False(sut.HostWorkedBefore("https://x.example/"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ForgetRecent_DropsWhatTheLastExitSaid_AndKeepsTheLongerHistory()
    {
        // Arrange
        var sut = NewSut();
        const string dead = "https://deadpages.example/match";
        const string good = "https://goodpages.example/match";
        sut.Record(Match, dead, null, "failed");
        sut.Record(Match, dead + "?2", null, "failed");
        sut.Record(Match, good, null, "working");

        // Act
        sut.ForgetRecent();

        // Assert
        Assert.False(sut.IsHostDemoted(dead));
        Assert.False(sut.WorkedHereRecently(Match, good, null));
        Assert.True(sut.HostWorkedBefore(good));
    }
}
