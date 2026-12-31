using System;
using System.Collections.Generic;
using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Client#505: a game searched again after the exit changes keeps the order its channels were listed
/// in (docs/STREAM_PLAYBACK_RULES.md "Exit changes").
/// </summary>
public class ChannelOrderAfterExitChangeTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LocalServiceConnection _connection = new();
    private readonly StreamSwitchingService _pool;
    private readonly (string League, string Home, string Away) _game;

    public ChannelOrderAfterExitChangeTests()
    {
        _pool = new StreamSwitchingService(connection: _connection);
        _game = (_fixture.Create<string>(), _fixture.Create<string>(), _fixture.Create<string>());
    }

    // ---- unit ----

    [Fact]
    public void SwitchToRow_FindsTheRowUnderItsNewNumber()
    {
        // Arrange
        Search("one", "two");
        _connection.NoteExitChanged();
        Restart();
        var two = Row("two");
        _pool.AddHealthyStream(two);
        var one = Row("one");
        _pool.AddHealthyStream(one);

        // Act
        var switched = ((IStreamSwitchingService)_pool).SwitchToRow(two);
        var gone = ((IStreamSwitchingService)_pool).SwitchToRow(Row("three"));

        // Assert
        Assert.True(switched);
        Assert.False(gone);
        Assert.Same(two, _pool.GetCurrentStream());
        Assert.Equal(2, _pool.GetCurrentStreamIndex());
    }

    // ---- business rules ----

    [Fact]
    public void VerdictsInReverseOrder_KeepTheListedOrder()
    {
        // Arrange
        Search("one", "two", "three");
        _pool.Cleanup();
        _connection.NoteExitChanged();

        // Act
        Search("three", "two", "one");

        // Assert
        Assert.Equal(["one", "two", "three"], Channels());
    }

    [Fact]
    public void AStreamThatDoesNotComeBack_LeavesNoGap()
    {
        // Arrange
        Search("one", "two", "three");
        _connection.NoteExitChanged();

        // Act
        Search("three", "one");

        // Assert
        Assert.Equal(["one", "three"], Channels());
    }

    [Fact]
    public void AStreamThatWasNotListed_GoesAfterTheOnesThatWere()
    {
        // Arrange
        Search("one", "two");
        _connection.NoteExitChanged();

        // Act
        Search("new", "two", "later", "one");

        // Assert
        Assert.Equal(["one", "two", "new", "later"], Channels());
    }

    [Fact]
    public void ALateAnswerFromEarlierInTheList_DoesNotMoveThePictureOrAskForAnAttach()
    {
        // Arrange — "three" answers first and is on screen.
        Search("one", "two", "three");
        _connection.NoteExitChanged();
        Restart();
        var playing = Row("three");
        _pool.AddHealthyStream(playing);
        _pool.ConfirmPlaying(playing);
        var indexChanges = new List<int>();
        using var indexes = _pool.CurrentStreamIndexChanged.Subscribe(indexChanges.Add);
        indexChanges.Clear();
        var overlays = new List<PlayerOverlayInfo?>();
        using var overlay = _pool.OverlayInfoChanged.Subscribe(overlays.Add);

        // Act
        _pool.AddHealthyStream(Row("one"));

        // Assert
        Assert.Equal(["one", "three"], Channels());
        Assert.Same(playing, _pool.GetCurrentStream());
        Assert.Same(playing, _pool.RowOnScreen);
        Assert.Empty(indexChanges);
        Assert.Equal(2, overlays[^1]?.Index);
    }

    [Fact]
    public void NextAndPrevious_WalkTheNumbersAsTheyNowStand()
    {
        // Arrange
        Search("one", "two", "three");
        _connection.NoteExitChanged();
        Restart();
        _pool.AddHealthyStream(Row("three"));
        _pool.AddHealthyStream(Row("one"));
        _pool.AddHealthyStream(Row("two"));

        // Act
        _pool.SwitchToNextStream();
        var next = _pool.GetCurrentStream()!.Stream.Channel;
        _pool.SwitchToPreviousStream();
        _pool.SwitchToPreviousStream();
        var previous = _pool.GetCurrentStream()!.Stream.Channel;

        // Assert
        Assert.Equal("one", next);
        Assert.Equal("two", previous);
    }

    [Fact]
    public void ARunThatIsStoppedAgain_StillKnowsTheStreamsNotYetBack()
    {
        // Arrange — the second run is stopped after one answer.
        Search("one", "two", "three");
        _connection.NoteExitChanged();
        Search("three");
        _connection.NoteExitChanged();

        // Act
        Search("three", "two", "one");

        // Assert
        Assert.Equal(["one", "two", "three"], Channels());
    }

    [Fact]
    public void ARunThatFindsNothing_DoesNotLoseTheOrder()
    {
        // Arrange
        Search("one", "two");
        _connection.NoteExitChanged();
        Search();

        // Act
        Search("two", "one");

        // Assert
        Assert.Equal(["one", "two"], Channels());
    }

    [Fact]
    public void APageThatWasHiddenBehindAChannel_TakesThatChannelsPlace()
    {
        // Arrange — "one-mirror" gave the same feed as "one", so it had no number of its own.
        Search("one", "two");
        var mirror = Row("one-mirror");
        mirror.ResolvedM3U8Url = Feed("one");
        _pool.AddHealthyStream(mirror);
        _connection.NoteExitChanged();

        // Act
        Search("two", "one-mirror");

        // Assert
        Assert.Equal(["one-mirror", "two"], Channels());
    }

    [Fact]
    public void WithNoExitChange_ALaterSearchNumbersItsChannelsAsTheyAreFound()
    {
        // Arrange
        Search("one", "two");
        _pool.Cleanup();

        // Act
        Search("two", "one");

        // Assert
        Assert.Equal(["two", "one"], Channels());
    }

    [Fact]
    public void AnotherGame_DoesNotFollowThisGamesOrder()
    {
        // Arrange
        Search("one", "two");
        _connection.NoteExitChanged();

        // Act
        _pool.Initialize(_game.League, _game.Away, _game.Home);
        _pool.AddHealthyStream(Row("two"));
        _pool.AddHealthyStream(Row("one"));

        // Assert
        Assert.Equal(["two", "one"], Channels());
    }

    private void Restart() => _pool.Initialize(_game.League, _game.Home, _game.Away);

    private void Search(params string[] verdicts)
    {
        Restart();
        foreach (var channel in verdicts)
            _pool.AddHealthyStream(Row(channel));
    }

    private static string Feed(string channel) => $"https://cdn.example.test/{channel}/index.m3u8";

    private EnrichedStream Row(string channel) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{channel}")
            .With(s => s.Channel, channel)
            .Without(s => s.PlayerStream)
            .Create())
        .With(e => e.ResolvedM3U8Url, Feed(channel))
        .Without(e => e.Health)
        .Create();

    private IEnumerable<string?> Channels() => _pool.GetHealthyStreams().Select(r => r.Stream.Channel);
}
