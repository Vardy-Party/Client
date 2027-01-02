using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// "Moving on" is only said when Next can reach another channel, and it starts after the channel
/// handed to the player (Client#517; docs/STREAM_PLAYBACK_RULES.md "No loops" rule 5).
/// </summary>
public class MovingOnReachesARowBusinessRulesTests
{
    private const string PageOne = "https://pages-one.example.test/match";
    private const string PageTwo = "https://pages-two.example.test/match";
    private const string North = "English - Channel North";
    private const string South = "English - Channel South";
    private const string East = "English - Channel East";
    private const string West = "English - Channel West";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private DateTimeOffset _now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private readonly PlaybackSessionController _session;
    private readonly List<string> _attaches = [];
    private readonly List<string> _statuses = [];
    private readonly List<PlaybackCommand> _commands = [];
    private readonly Dictionary<EnrichedStream, string?> _answers = new(ReferenceEqualityComparer.Instance);

    public MovingOnReachesARowBusinessRulesTests() => _session = new PlaybackSessionController(() => _now);

    private EnrichedStream Row(string chip, string playlist, string page = PageOne) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, page)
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

    private PlaybackPoolCommandActions Actions() => new(
        _session,
        _pool,
        (row, _) => Task.FromResult(_answers.GetValueOrDefault(row)),
        (url, cached, force) =>
        {
            _attaches.Add(url);
            _session.BeginAttach(url, cached, force);
        },
        command =>
        {
            _commands.Add(command);
            if (command.SwitchPoolToNext)
                _pool.SwitchToNextStream();
        });

    private void ShowPicture(EnrichedStream row)
    {
        _session.BeginAttach(row.ResolvedM3U8Url!, usedCachedUrl: false);
        _session.Handle(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(row);
    }

    [Fact]
    public async Task ACdnOutageAdvanceOntoARowWhoseLinkFails_MovesOnToTheNextChannel()
    {
        // Arrange: north cannot be reached; south holds no link and none can be had.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        var east = Row(East, Playlist("east"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        _pool.AddHealthyStream(east);
        var actions = Actions();
        _session.BeginAttach(north.ResolvedM3U8Url!, usedCachedUrl: false);
        await CannotReachTheCdnAsync(actions);
        south.RequestHeaders = null;
        south.ResolvedM3U8Url = null;
        _attaches.Clear();

        // Act
        await actions.SwitchToCurrentAsync(force: false, _statuses.Add, action => action());
        await actions.SwitchToCurrentAsync(force: false, _statuses.Add, action => action());

        // Assert
        Assert.Same(east, _pool.GetCurrentStream());
        Assert.Equal([east.ResolvedM3U8Url!], _attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelWithNoLinkAndNoHeaders_IsAskedForOneOnlyWhenNothingIsInThePlayer(bool nothingInThePlayer)
    {
        // Arrange: north is attached and either left as unreachable or showing its picture; south then
        // holds no link, and no playback headers that would make its link single-use.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var actions = Actions();
        if (nothingInThePlayer)
        {
            _session.BeginAttach(north.ResolvedM3U8Url!, usedCachedUrl: false);
            await CannotReachTheCdnAsync(actions);
        }
        else
        {
            ShowPicture(north);
            _pool.SwitchToStream(1);
        }

        south.RequestHeaders = null;
        south.ResolvedM3U8Url = null;
        _answers[south] = Playlist("south-2");
        _attaches.Clear();

        // Act
        var attached = await actions.SwitchToCurrentAsync(force: false, _statuses.Add, action => action());

        // Assert
        Assert.Same(south, _pool.GetCurrentStream());
        Assert.Equal(nothingInThePlayer, attached);
        Assert.Equal(nothingInThePlayer ? [Playlist("south-2")] : [], _attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedSwitchBackToAChannelWithAHiddenDuplicate_StaysAndSaysSo(bool newerAnswer)
    {
        // Arrange: north's picture is up and hides a duplicate (or holds a newer answer) that Next
        // cannot open; south is the only other channel and its switch finds nothing.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        south.ResolvedM3U8Url = Playlist("south");
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var actions = Actions();
        ShowPicture(north);
        _pool.AddHealthyStream(newerAnswer
            ? Row(North, Playlist("north-2"))
            : Row(West, Playlist("north"), PageTwo));
        south.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);

        // Act
        await actions.SwitchToCurrentAsync(force: false, _statuses.Add, action => action());

        // Assert
        Assert.Equal(PlaybackUrlReusePolicy.SwitchFailedText(South), _statuses[^1]);
        Assert.DoesNotContain(_commands, command => command.SwitchPoolToNext);
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Empty(_attaches);
    }

    [Fact]
    public async Task Next_WithOnlyAHiddenDuplicateUntried_SaysThereIsNoOtherStream()
    {
        // Arrange: south's switch has failed, so nothing but north's hidden duplicate is untried.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var actions = Actions();
        ShowPicture(north);
        _pool.AddHealthyStream(Row(West, Playlist("north"), PageTwo));
        south.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Act
        var effects = _session.Handle(MediaEngineEvent.UserNext());

        // Assert
        var effect = Assert.Single(effects);
        Assert.Equal(PlaybackEffectKind.None, effect.Kind);
        Assert.Equal(PlaybackPolicy.NoOtherWorkingStreamText, effect.Reason);
    }

    /// <summary>The player cannot reach the current attach's CDN until the session moves on, as a host runs it.</summary>
    private async Task CannotReachTheCdnAsync(PlaybackPoolCommandActions actions)
    {
        actions.DelayAsync = _ => Task.CompletedTask;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var command = PlaybackCommand.FromEffects(
                _session.Handle(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, PlaybackCloseReasons.CdnUnreachable)));
            if (command.RetryFreshResolve)
                await actions.RetryFreshResolveAsync();
            if (!command.SwitchPoolToNext)
                continue;
            actions.ClearCurrentResolvedUrl();
            _pool.SwitchToNextStream();
            return;
        }
    }

    [Fact]
    public async Task AStreamLeftForSlownessInAnOutage_IsNotReloadedOnceTheSwitchIsGivenUp()
    {
        // Arrange: north's playlist is failing to reload, it is left for slowness, and nothing has been
        // attached by the time the session times it again.
        var north = Row(North, Playlist("north"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row(South, Playlist("south")));
        var actions = Actions();
        ShowPicture(north);
        var reload = new PlaylistReloadSession();
        reload.NoteFailure(_now);
        _session.TrackPlaylistReload(reload);
        _session.Handle(MediaEngineEvent.Buffering(_session.Snapshot.AttachGeneration, true));
        var left = false;
        var wait = (int)(PlaybackPolicy.StallSwitchLimit + PlaybackPolicy.SlowSwitchRearmDelay).TotalSeconds + 1;
        for (var second = 0; second <= wait; second++)
        {
            left |= _session.Handle(MediaEngineEvent.StallCheck(_session.Snapshot.AttachGeneration))
                .Any(effect => effect.Kind == PlaybackEffectKind.AdvanceToNext);
            _now += TimeSpan.FromSeconds(1);
        }

        // Act: a switch back onto the row holding the same link.
        north.UnusedResolvedUrl = true;
        var attached = await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.True(left);
        Assert.False(attached);
        Assert.Empty(_attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHeadWithItsOwnSwitch_AttachesAHeldAddressOnlyOnceItIsAbandoned(bool abandoned)
    {
        // Arrange: a head that asks the shared decision and attaches without force, as Android does.
        var north = Row(North, Playlist("north"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row(South, Playlist("south")));
        var actions = Actions();
        _session.BeginAttach(north.ResolvedM3U8Url!);
        _answers[north] = Playlist("north-live");
        if (abandoned)
            await CannotReachTheCdnAsync(actions);
        else
            _session.Handle(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        var held = _session.Snapshot.CurrentUrl!;

        // Act
        var effects = _session.IsInPlayer(held, held) ? [] : _session.BeginAttach(held);

        // Assert
        Assert.Equal(abandoned, effects.Any(effect => effect.Kind == PlaybackEffectKind.Attach));
    }

    [Fact]
    public async Task AnUnreachableStreamHoldingTheSameKeptLinkAgain_IsAttached()
    {
        // Arrange: north was left as CDN unreachable, then warmed again at the address it had, and the
        // only other channel's switch finds nothing.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var actions = Actions();
        _session.BeginAttach(north.ResolvedM3U8Url!);
        _answers[north] = Playlist("north-live");
        south.ResolvedM3U8Url = null;
        await CannotReachTheCdnAsync(actions);
        _attaches.Clear();
        north.ResolvedM3U8Url = Playlist("north-live");
        north.UnusedResolvedUrl = true;

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Equal([Playlist("north-live")], _attaches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AFailedSwitchAfterAnUnreachableFirstStream_AsksItAgain_AndAttachesOrCloses(
        bool stillNothing, bool hadShownVideo)
    {
        // Arrange: north, the first stream, was left as CDN unreachable, before or after it showed video
        // (Client#538); the only other channel's switch finds nothing.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(south);
        var actions = Actions();
        if (hadShownVideo)
            ShowPicture(north);
        else
            _session.BeginAttach(north.ResolvedM3U8Url!);
        _answers[north] = Playlist("north-live");
        south.ResolvedM3U8Url = null;
        await CannotReachTheCdnAsync(actions);
        _attaches.Clear();

        // Act: the failed switch moves on, and the host switches to the row it lands on, unless the
        // session has closed by then.
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());
        if (stillNothing)
            _answers[north] = null;
        if (!_commands.Any(command => command.CloseSession))
            await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert: with nothing to be had, the session closes rather than rest on the stopped picture. Once
        // north has shown video it counts as tried, so it closes at once, as CDN unreachable (Client#538).
        var closes = stillNothing || hadShownVideo;
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Equal(closes ? [] : [Playlist("north-live")], _attaches);
        Assert.Equal(closes, _commands.Any(command => command.CloseSession));
        if (hadShownVideo)
            Assert.StartsWith(PlaybackCloseReasons.CdnUnreachable, _commands.Last(command => command.CloseSession).CloseReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedSwitch_MovesOnFromTheChannelHandedToThePlayerBeforeItShowedVideo(bool newerAnswer)
    {
        // Arrange: north showed video, south was attached and has not yet, and south's row is then
        // answered at another address while the switch to east finds nothing.
        var north = Row(North, Playlist("north"));
        var south = Row(South, Playlist("south"));
        var east = Row(East, Playlist("east"));
        var west = Row(West, Playlist("west"));
        foreach (var row in new[] { north, south, east, west })
            _pool.AddHealthyStream(row);
        var actions = Actions();
        ShowPicture(north);
        _answers[south] = Playlist("south-live");
        _pool.SwitchToStream(1);
        await actions.SwitchToCurrentAsync(force: true, showStatus: null, action => action());
        east.ResolvedM3U8Url = null;
        _pool.SwitchToStream(2);
        if (newerAnswer)
            _pool.AddHealthyStream(Row(South, Playlist("south-2")));
        else
            south.ResolvedM3U8Url = null;

        // Act
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action());

        // Assert
        Assert.Same(west, _pool.GetCurrentStream());
    }
}
