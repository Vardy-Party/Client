using System.Collections.Generic;
using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The same catalog page and chip takes one channel number, whatever playlist address a later
/// ask answers with (docs/STREAM_PLAYBACK_RULES.md "Healthy pool dedup", Client#459).
/// </summary>
public class SameCatalogRowDedupBusinessRulesTests
{
    private const string PageOne = "https://pages-one.example.test/match";
    private const string PageTwo = "https://pages-two.example.test/match";
    private const string North = "English - Channel North";
    private const string South = "English - Channel South";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string page, string chip, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, page)
            .With(s => s.Channel, chip)
            .With(s => s.PlayerStream, chip)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private static string Playlist(string name) => $"https://cdn.example.test/{name}/index.m3u8";

    private List<string> Visible() =>
        _pool.GetHealthyStreams().Select(s => s.Stream.PlayerStream).ToList();

    [Fact]
    public void SamePageAndChipAtANewPlaylistAddress_KeepsOneChannelNumber()
    {
        // Arrange
        var first = Row(PageOne, North, Playlist("first"));
        _pool.AddHealthyStream(first);
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        var again = Row(PageOne, North, Playlist("again"));

        // Act
        _pool.AddHealthyStream(again);

        // Assert
        Assert.Equal([North, South], Visible());
        Assert.Same(first, _pool.GetCurrentStream());
        Assert.Same(again, Assert.Single(_pool.GetMergedFallbacks(first)));
    }

    [Fact]
    public void AChipHiddenUnderAnotherPage_AnsweredAtANewAddress_IsNotListedAgain()
    {
        // Arrange: page two's chip is the same stream as page one's, so it is hidden.
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("shared")));
        _pool.AddHealthyStream(Row(PageTwo, North, Playlist("shared")));

        // Act
        _pool.AddHealthyStream(Row(PageTwo, North, Playlist("later")));

        // Assert
        Assert.Equal([North], Visible());
    }

    [Fact]
    public void RepeatedAnswers_KeepOnlyTheNewestSpareForThatPageAndChip()
    {
        // Arrange
        var visible = Row(PageOne, North, Playlist("first"));
        _pool.AddHealthyStream(visible);
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("second")));
        var newest = Row(PageOne, North, Playlist("third"));

        // Act
        _pool.AddHealthyStream(newest);

        // Assert
        Assert.Same(newest, Assert.Single(_pool.GetMergedFallbacks(visible)));
    }

    [Fact]
    public void AFailedEntry_IsReplacedInPlaceByTheNewerAnswer()
    {
        // Arrange
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("first")));
        var newer = Row(PageOne, North, Playlist("second"));
        _pool.AddHealthyStream(newer);

        // Act
        var removed = _pool.RemoveCurrentStream();

        // Assert
        Assert.True(removed);
        Assert.Same(newer, Assert.Single(_pool.GetHealthyStreams()));
    }

    [Fact]
    public void ALaterRowOnTheNewAddress_MergesIntoTheSameEntry()
    {
        // Arrange
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("first")));
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("second")));

        // Act
        _pool.AddHealthyStream(Row(PageTwo, North, Playlist("second")));

        // Assert
        Assert.Single(_pool.GetHealthyStreams());
    }

    [Theory]
    [InlineData(PageTwo, North)]
    [InlineData(PageOne, South)]
    [InlineData(PageOne + "?id=2", North)]
    public void AnotherPageOrAnotherChip_WithItsOwnPlaylist_StaysItsOwnRow(string page, string chip)
    {
        // Arrange: a chip name alone does not prove two pages carry one stream.
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("first")));

        // Act
        _pool.AddHealthyStream(Row(page, chip, Playlist("other")));

        // Assert
        Assert.Equal(2, _pool.GetHealthyStreams().Count);
    }
}
