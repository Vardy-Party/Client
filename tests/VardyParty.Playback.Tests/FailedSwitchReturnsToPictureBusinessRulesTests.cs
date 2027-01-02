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
/// A failed switch with nothing untried leaves the channel on the picture that is up, even when that
/// row's address has moved, so a newer answer for the failed channel is never shown without being
/// attached (Client#471; docs/STREAM_PLAYBACK_RULES.md "No loops" rule 5).
/// </summary>
public class FailedSwitchReturnsToPictureBusinessRulesTests
{
    private const string PageOne = "https://pages-one.example.test/match";
    private const string North = "English - Channel North";
    private const string South = "English - Channel South";
    private const string East = "English - Channel East";
    private const string West = "English - Channel West";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string chip, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, PageOne)
            .With(s => s.Channel, chip)
            .With(s => s.PlayerStream, chip)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .With(e => e.RequestHeaders, new Dictionary<string, string> { ["Cookie"] = "fb=1" })
        .Without(e => e.RewrittenSegments)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private static string Playlist(string name) => $"https://cdn.example.test/{name}/index.m3u8";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelAnsweringWithTheAddressInThePlayer_LeavesTheChannelOnThePictureAndMovesOn(bool third)
    {
        // Arrange: north's picture is up and its row no longer holds the address; south answers with it.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        if (third)
            _pool.AddHealthyStream(Row(East, Playlist("east")));
        var attaches = new List<string>();
        var commands = new List<PlaybackCommand>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (row, _) =>
            {
                row.ResolvedM3U8Url = Playlist("north");
                return Task.FromResult<string?>(Playlist("north"));
            },
            (url, _, _) => attaches.Add(url),
            commands.Add);
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        north.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);

        // Act
        var switched = await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.False(switched);
        Assert.Empty(attaches);
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.True(_pool.IsSkippedInCycle(south));
        Assert.Equal(third, commands.Count == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSkippedChannelPickedAgain_NeverTakesTheChannelFromThePicture(bool warmed)
    {
        // Arrange: north's picture is up at an address its row no longer holds. South either answered with
        // it and was skipped, or was warmed with it.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var attaches = new List<string>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (row, _) =>
            {
                row.ResolvedM3U8Url = Playlist("north");
                row.UnusedResolvedUrl = true;
                return Task.FromResult<string?>(Playlist("north"));
            },
            (url, _, _) => attaches.Add(url),
            _ => { });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        north.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);
        if (warmed)
        {
            south.ResolvedM3U8Url = Playlist("north");
            south.UnusedResolvedUrl = true;
            south.RequestHeaders = null;
        }
        else
        {
            await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
            _pool.SwitchToStream(1);
        }

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Null(south.ResolvedM3U8Url);
        Assert.Empty(attaches);
    }

    [Fact]
    public async Task TheChannelOnScreenAnsweringWithItsOwnAddress_IsNotMarkedTried()
    {
        // Arrange
        var north = Row(North, Playlist("north"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row(South, Playlist("south")));
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (_, _) => Task.FromResult<string?>(Playlist("north")),
            (_, _, _) => { },
            _ => { });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);

        // Act
        var switched = await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.False(switched);
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.False(_pool.IsSkippedInCycle(north));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("north-moved", null)]
    [InlineData(null, "north")]
    [InlineData("north-moved", "north")]
    public async Task ANewerAnswerForTheFailedChannel_WaitsWhileThePictureKeepsItsChannel(
        string? newAddress, string? resolved)
    {
        // Arrange: north's picture is up, its feed has failed and its row no longer holds the address;
        // the switch to south then finds nothing (or only north's failed feed, at another address).
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var attaches = new List<string>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (_, _) => Task.FromResult(resolved is null ? null : Playlist(resolved) + "?session=2"),
            (url, _, _) => attaches.Add(url),
            _ => { });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        _pool.MarkTriedInCycle(north, Playlist("north"), "failed");
        north.ResolvedM3U8Url = newAddress is null ? null : Playlist(newAddress);
        south.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
        var newer = Row(South, Playlist("south-2"));

        // Act
        _pool.AddHealthyStream(newer);

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Same(newer, _pool.GetHealthyStreams()[1]);
        Assert.Empty(attaches);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void ASkipInsideTheIndexSubscriber_ReturnsWithoutResolvingOrAttaching(bool addressMoved, bool noAddress)
    {
        // Arrange: a host that attaches on each index change, outside the pool's own suppression.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        south.RequestHeaders = null;
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var resolves = new List<EnrichedStream>();
        var attaches = new List<string>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (row, _) =>
            {
                resolves.Add(row);
                return Task.FromResult<string?>(Playlist("north-fresh"));
            },
            (url, _, _) => attaches.Add(url),
            _ => { });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        _pool.MarkTriedInCycle(north, Playlist("north"), "failed");
        if (addressMoved)
            north.ResolvedM3U8Url = null;
        south.ResolvedM3U8Url = noAddress ? null : Playlist("north") + "?session=2";
        var armed = false;
        var suppressed = false;
        void Suppressed(Action action)
        {
            suppressed = true;
            try { action(); }
            finally { suppressed = false; }
        }

        using var subscription = _pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (!armed || suppressed)
                return;
            var current = _pool.GetCurrentStream()!;
            if (noAddress && ReferenceEquals(current, south))
                actions.SkipFailedSwitchTarget(current, session.Snapshot.CurrentUrl, null, Suppressed);
            else
                _ = actions.SwitchToCurrentAsync(force: false, showStatus: null, Suppressed);
        }));
        armed = true;

        // Act
        _pool.SwitchToStream(1);

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Empty(resolves);
        Assert.Empty(attaches);
    }

    [Theory]
    [InlineData("north-moved", false, false, false)]
    [InlineData(null, false, false, false)]
    [InlineData("north-moved", true, false, false)]
    [InlineData("north-moved", false, true, false)]
    [InlineData(null, false, true, false)]
    [InlineData("north-moved", true, true, false)]
    [InlineData("north-moved", false, true, true)]
    [InlineData(null, false, true, true)]
    [InlineData("north-moved", true, true, true)]
    public async Task MovingOnFromAFailedSwitch_NeverAttachesTheStreamAlreadyOnScreen(
        string? newAddress, bool failedFeed, bool anotherRow, bool targetListedFirst)
    {
        // Arrange: north's picture is up and its row no longer holds the address the player was given;
        // the switch to south finds nothing, or only a feed that already failed.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        var east = Row(East, Playlist("east"));
        _pool.AddHealthyStream(targetListedFirst ? south : north);
        _pool.AddHealthyStream(targetListedFirst ? north : south);
        if (anotherRow)
            _pool.AddHealthyStream(east);
        var attaches = new List<string>();
        var session = new PlaybackSessionController();
        PlaybackPoolCommandActions actions = null!;
        actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (row, _) => Task.FromResult(
                ReferenceEquals(row, north) ? Playlist("north-again")
                : failedFeed ? Playlist("gone") : null),
            (url, _, _) => attaches.Add(url),
            command =>
            {
                // As a host does: move the index, then attach what it now rests on.
                if (command.SwitchPoolToNext && _pool.SwitchToNextStream())
                    _ = actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
            });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        _pool.MarkTriedInCycle(Row(West, Playlist("gone")), Playlist("gone"), "failed");
        north.ResolvedM3U8Url = newAddress is null ? null : Playlist(newAddress);
        south.ResolvedM3U8Url = null;
        _pool.SwitchToRow(south);

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Equal(anotherRow ? [Playlist("east")] : [], attaches);
        Assert.Same(anotherRow ? east : north, _pool.GetCurrentStream());
    }

    [Theory]
    [InlineData("north-moved", false, false)]
    [InlineData(null, false, false)]
    [InlineData("north-moved", true, false)]
    [InlineData(null, true, false)]
    [InlineData("north-moved", false, true)]
    [InlineData(null, true, true)]
    public async Task ARowResolvingToTheFeedOnScreen_IsNeverAttached(
        string? newAddress, bool anotherRow, bool cached)
    {
        // Arrange: north's picture is up and its row no longer holds the address the player was given;
        // south answers with that feed under another token.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        var east = Row(East, Playlist("east"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        if (anotherRow)
            _pool.AddHealthyStream(east);
        var sameFeed = Playlist("north") + "?session=2";
        var attaches = new List<string>();
        var commands = new List<PlaybackCommand>();
        var session = new PlaybackSessionController();
        PlaybackPoolCommandActions actions = null!;
        actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            cached ? null : (row, _) => Task.FromResult<string?>(ReferenceEquals(row, south) ? sameFeed : Playlist("east")),
            (url, _, _) => attaches.Add(url),
            command =>
            {
                // As a host does: move the index, then attach what it now rests on.
                commands.Add(command);
                if (command.SwitchPoolToNext && _pool.SwitchToNextStream())
                    _ = actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
            });
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        north.ResolvedM3U8Url = newAddress is null ? null : Playlist(newAddress);
        south.ResolvedM3U8Url = cached ? sameFeed : null;
        if (cached)
            south.RequestHeaders = null;
        east.RequestHeaders = null;
        _pool.SwitchToRow(south);

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Equal(anotherRow ? [Playlist("east")] : [], attaches);
        Assert.Same(anotherRow ? east : north, _pool.GetCurrentStream());
        Assert.DoesNotContain(commands, command => command.CloseSession);
    }

    [Fact]
    public async Task WithAnotherUntriedRow_TheFailedSwitchStillMovesOn()
    {
        // Arrange
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        _pool.AddHealthyStream(Row(East, Playlist("east")));
        var commands = new List<PlaybackCommand>();
        var session = new PlaybackSessionController();
        var actions = new PlaybackPoolCommandActions(
            session, _pool, (_, _) => Task.FromResult<string?>(null), (_, _, _) => { }, commands.Add);
        session.BeginAttach(Playlist("north"), usedCachedUrl: false);
        _pool.ConfirmPlaying(north);
        north.ResolvedM3U8Url = null;
        south.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.True(Assert.Single(commands).SwitchPoolToNext);
    }

    private sealed class Indexes(Action changed) : IObserver<int>
    {
        public void OnNext(int value) => changed();

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
