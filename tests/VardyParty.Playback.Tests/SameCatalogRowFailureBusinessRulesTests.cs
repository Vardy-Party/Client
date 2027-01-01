using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// A newer answer for a page and chip is never lost behind a failed entry: it takes the channel in
/// place unless the old one is the picture playing, and the session does not close while it is
/// untried (docs/STREAM_PLAYBACK_RULES.md "Healthy pool dedup" rule 7).
/// </summary>
public class SameCatalogRowFailureBusinessRulesTests
{
    private const string PageOne = "https://pages-one.example.test/match";
    private const string PageTwo = "https://pages-two.example.test/match";
    private const string North = "English - Channel North";
    private const string South = "English - Channel South";
    private const string Dead = "java.net.UnknownHostException";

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFreshAnswerForAFailedEntry_TakesItsChannelWithoutTheMark(bool feedFailed)
    {
        // Arrange
        var first = Row(PageOne, North, Playlist("first"));
        _pool.AddHealthyStream(first);
        _pool.MarkTriedInCycle(first, feedFailed ? first.ResolvedM3U8Url : null, "Couldn't switch");
        var fresh = Row(PageOne, North, Playlist("second"));

        // Act
        _pool.AddHealthyStream(fresh);

        // Assert
        Assert.Same(fresh, Assert.Single(_pool.GetHealthyStreams()));
        Assert.False(_pool.IsSkippedInCycle(fresh));
    }

    [Fact]
    public void ASpareHeldWhilePlaying_IsPromotedWithoutTheFailedMark()
    {
        // Arrange
        var first = Row(PageOne, North, Playlist("first"));
        _pool.AddHealthyStream(first);
        var spare = Row(PageOne, North, Playlist("second"));
        _pool.AddHealthyStream(spare);
        _pool.MarkTriedInCycle(first, first.ResolvedM3U8Url, "failed");

        // Act
        var untried = _pool.HasUntriedAfterRemovingCurrent();
        _pool.RemoveCurrentStream();

        // Assert
        Assert.True(untried);
        Assert.Same(spare, _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(spare));
    }

    [Fact]
    public void ARowThatIsNotPlaying_TakesTheNewerAnswerInPlace()
    {
        // Arrange
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("north")));
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        var fresh = Row(PageOne, South, Playlist("south-2"));

        // Act
        _pool.AddHealthyStream(fresh);

        // Assert
        Assert.Equal(2, _pool.GetHealthyStreams().Count);
        Assert.Same(fresh, _pool.GetHealthyStreams()[1]);
    }

    [Fact]
    public void ThePictureStillPlayingDuringASwitch_IsNotSwapped()
    {
        // Arrange: north is playing while the viewer's switch to south resolves.
        var playing = Row(PageOne, North, Playlist("north"));
        _pool.AddHealthyStream(playing);
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        _pool.ConfirmPlaying(playing);
        _pool.SwitchToStream(1);

        // Act
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("north-2")));

        // Assert
        Assert.Same(playing, _pool.GetHealthyStreams()[0]);
    }

    [Fact]
    public void AHigherRankedDuplicate_DoesNotReplaceThePictureStillPlayingDuringASwitch()
    {
        // Arrange: north is playing while the viewer's switch to south resolves.
        var playing = Row(PageOne, North, Playlist("north"));
        _pool.AddHealthyStream(playing);
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        _pool.ConfirmPlaying(playing);
        _pool.SwitchToStream(1);
        var mirror = Row(PageTwo, North, Playlist("north"));
        mirror.Stream.Reputation = StreamReputation.VeryGood;

        // Act
        _pool.AddHealthyStream(mirror);

        // Assert
        Assert.Same(playing, _pool.GetHealthyStreams()[0]);
        Assert.Same(playing, _pool.RowOnScreen);
    }

    [Fact]
    public void AnotherPagesAnswerForAHiddenChip_ReplacesAFailedEntry()
    {
        // Arrange
        var visible = Row(PageOne, North, Playlist("shared"));
        _pool.AddHealthyStream(visible);
        _pool.AddHealthyStream(Row(PageTwo, North, Playlist("shared")));
        _pool.MarkTriedInCycle(visible, visible.ResolvedM3U8Url, "failed");
        var fresh = Row(PageTwo, North, Playlist("later"));

        // Act
        _pool.AddHealthyStream(fresh);

        // Assert
        Assert.Same(fresh, Assert.Single(_pool.GetHealthyStreams()));
        Assert.False(_pool.IsSkippedInCycle(fresh));
    }

    [Fact]
    public void AMarkedRowStillOnScreen_IsNotSwapped()
    {
        // Arrange: it showed video and is still what the player holds.
        var first = Row(PageOne, North, Playlist("first"));
        _pool.AddHealthyStream(first);
        _pool.ConfirmPlaying(first);
        _pool.MarkTriedInCycle(first, first.ResolvedM3U8Url, "failed");

        // Act
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("second")));

        // Assert
        Assert.Same(first, _pool.GetCurrentStream());
        Assert.True(_pool.HasUntriedNewerAnswerForCurrent());
    }

    [Fact]
    public void TheHeldAnswer_TakesTheChannelOnceAnotherPictureShows()
    {
        // Arrange
        var north = Row(PageOne, North, Playlist("north"));
        var south = Row(PageOne, South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        _pool.ConfirmPlaying(north);
        _pool.MarkTriedInCycle(north, north.ResolvedM3U8Url, "failed");
        var fresh = Row(PageOne, North, Playlist("north-2"));
        _pool.AddHealthyStream(fresh);
        _pool.SwitchToStream(1);

        // Act
        _pool.ConfirmPlaying(south);

        // Assert
        Assert.Same(fresh, _pool.GetHealthyStreams()[0]);
        Assert.Same(south, _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(fresh));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void TheCurrentRowReplacedWithNothingOnScreen_IsAttached(bool anotherPictureShows, int attaches)
    {
        // Arrange: the current row failed before it showed anything.
        var north = Row(PageOne, North, Playlist("north"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        if (anotherPictureShows)
        {
            _pool.ConfirmPlaying(north);
            _pool.SwitchToStream(1);
        }

        var current = _pool.GetCurrentStream()!;
        _pool.MarkTriedInCycle(current, current.ResolvedM3U8Url, "failed");
        var indexes = new List<int>();
        using var subscription = _pool.CurrentStreamIndexChanged.Subscribe(new Indexes(indexes));
        indexes.Clear();

        // Act
        var fresh = Row(PageOne, current.Stream.Channel, Playlist("fresh"));
        _pool.AddHealthyStream(fresh);

        // Assert
        Assert.Same(fresh, _pool.GetCurrentStream());
        Assert.Equal(attaches, indexes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNewerAnswer_IsTakenBeforeAMirror(bool feedFailed)
    {
        // Arrange: a mirror and then a newer answer are held behind the playing row.
        var first = Row(PageOne, North, Playlist("shared"));
        _pool.AddHealthyStream(first);
        _pool.ConfirmPlaying(first);
        _pool.AddHealthyStream(Row(PageTwo, North, Playlist("shared")));
        var newer = Row(PageOne, North, Playlist("later"));
        _pool.AddHealthyStream(newer);
        _pool.MarkTriedInCycle(first, feedFailed ? first.ResolvedM3U8Url : null, "failed");

        // Act
        _pool.RemoveCurrentStream();

        // Assert
        Assert.Same(newer, _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(newer));
    }

    [Fact]
    public void ANewerAnswerBehindAHigherRankedMirror_KeepsItsOwnAddress()
    {
        // Arrange: the mirror outranks the first page on a channel that is not playing.
        _pool.AddHealthyStream(Row(PageOne, South, Playlist("south")));
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("shared")));
        var mirror = Row(PageTwo, North, Playlist("shared"));
        mirror.Stream.Reputation = StreamReputation.VeryGood;
        _pool.AddHealthyStream(mirror);
        _pool.SwitchToStream(1);
        _pool.ConfirmPlaying(mirror);
        var newer = Row(PageOne, North, Playlist("later"));
        _pool.AddHealthyStream(newer);
        _pool.MarkTriedInCycle(mirror, mirror.ResolvedM3U8Url, "failed");

        // Act
        var untried = _pool.HasUntriedNewerAnswerForCurrent();
        _pool.RemoveCurrentStream();

        // Assert
        Assert.True(untried);
        Assert.Same(newer, _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(newer));
    }

    [Theory]
    [InlineData(Dead)]
    [InlineData("HTTP 503")]
    public async Task ASingleChipPool_PlaysTheNewerAnswerInsteadOfClosing(string error)
    {
        // Arrange: a newer answer arrived while the only channel was playing, then it failed.
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("first")));
        var attached = string.Empty;
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(session, _pool, resolveFresh: null, (url, _, _) => attached = url, _ => { });
        session.BeginAttach(Playlist("first"), usedCachedUrl: false);
        var generation = session.Snapshot.AttachGeneration;
        session.Handle(MediaEngineEvent.Ready(generation));
        _pool.AddHealthyStream(Row(PageOne, North, Playlist("second")));

        // Act: the same stream is retried first; play each retry until the session gives the row up.
        var command = new PlaybackCommand();
        for (var i = 0; i < 20 && !command.RemoveCurrentFromPool && !command.CloseSession && !command.Stop; i++)
        {
            command = PlaybackCommand.FromEffects(session.Handle(
                MediaEngineEvent.Error(session.Snapshot.AttachGeneration, error)));
            if (command.AttachUrl is { } retry && !command.RemoveCurrentFromPool)
                session.BeginAttach(retry, usedCachedUrl: false);
        }

        if (command.ClearResolvedUrl)
            actions.ClearCurrentResolvedUrl();
        if (command.RemoveCurrentFromPool)
            actions.RemoveCurrentFromPool();
        if (command.AttachCurrentAfterRemove)
            await actions.AttachCurrentFromPoolAsync();

        // Assert
        Assert.False(command.CloseSession);
        Assert.False(command.Stop);
        Assert.Equal(Playlist("second"), attached);
    }

    private sealed class Indexes(List<int> seen) : IObserver<int>
    {
        public void OnNext(int value) => seen.Add(value);

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
