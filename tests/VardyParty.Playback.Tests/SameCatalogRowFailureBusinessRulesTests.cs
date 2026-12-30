using System;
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
        var untried = _pool.HasUntriedOther();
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
}
