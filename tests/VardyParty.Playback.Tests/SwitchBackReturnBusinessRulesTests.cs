using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Mid-play switch-back (docs/STREAM_PLAYBACK_RULES.md): after an outage the app returns to the
/// channel it left unless the viewer chose another, and a channel passed over as the same feed does
/// not cost the picture its retry (Client#521).
/// </summary>
public class SwitchBackReturnBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private DateTimeOffset _now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private EnrichedStream Row(string channel) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, $"English - Channel {channel}")
            .With(s => s.PlayerStream, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/index.m3u8")
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private (PlaybackPoolCommandActions Actions, PlaybackSessionController Session, List<string> Attaches) PictureUp(
        params EnrichedStream[] rows)
    {
        foreach (var row in rows)
            _pool.AddHealthyStream(row);
        var session = new PlaybackSessionController(() => _now);
        var attaches = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            (_, _) => Task.FromResult<string?>("https://cdn.example.test/north/fresh.m3u8"),
            (url, cached, force) =>
            {
                attaches.Add(url);
                session.BeginAttach(url, cached, force);
            },
            _ => { })
        {
            DelayAsync = _ => Task.CompletedTask,
        };
        session.BeginAttach(rows[0].ResolvedM3U8Url!, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(rows[0]);
        return (actions, session, attaches);
    }

    [Theory]
    [InlineData(false, SwitchBackAction.SwitchBack)]
    [InlineData(true, SwitchBackAction.Stop)]
    public async Task AfterAnOutage_TheRecoveredChannelIsReturnedToUnlessTheViewerChoseAnother(
        bool viewerPressedNext, SwitchBackAction expected)
    {
        // Arrange: the outage moves on to the next channel's kept link.
        var (actions, session, _) = PictureUp(Row("north"), Row("south"), Row("east"));
        session.Handle(MediaEngineEvent.Error(
            session.Snapshot.AttachGeneration,
            "Source error [network connection failed] ConnectException: Connection refused"));
        _pool.SwitchToNextStream();
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());
        if (viewerPressedNext)
        {
            actions.NotifyViewerNavigation(next: true);
            _pool.SwitchToNextStream();
            await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());
        }

        // Act: the left playlist answers twice and the dwell on the backup passes.
        _now += PlaybackPolicy.SwitchBackMinBackupDwell;
        session.SwitchBack.NoteProbe(playable: true, statusCode: 200, _now);
        session.SwitchBack.NoteProbe(playable: true, statusCode: 200, _now);
        var decision = session.SwitchBack.Next(_now);

        // Assert
        Assert.Equal(expected, decision.Action);
    }

    [Fact]
    public async Task ARefusedChannelWithNothingElseToTry_LeavesTheRetryToBringThePictureBack()
    {
        // Arrange: the picture errors; the only other channel's kept link has become the same feed.
        var north = Row("north");
        var south = Row("south");
        var (actions, session, attaches) = PictureUp(north, south);
        south.ResolvedM3U8Url = north.ResolvedM3U8Url + "?token=2";
        var backoff = new TaskCompletionSource();
        actions.DelayAsync = _ => backoff.Task;
        session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, "Source error"));
        var retry = actions.RetryFreshResolveAsync();
        actions.NotifyViewerNavigation(next: true);
        _pool.SwitchToNextStream();
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());

        // Act
        backoff.SetResult();
        await retry;

        // Assert
        Assert.Same(north, _pool.GetCurrentStream());
        Assert.Equal(["https://cdn.example.test/north/fresh.m3u8"], attaches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALapBackToTheLeftChannel_IsNeverAttachedOverByItsOldLink(bool shownVideoAgain)
    {
        // Arrange: north is left in an outage, south plays and then fails, and the advance comes back
        // round to north on a fresh link.
        var north = Row("north");
        var (actions, session, attaches) = PictureUp(north, Row("south"));
        var outage = PlaybackCommand.FromEffects(session.Handle(MediaEngineEvent.Error(
            session.Snapshot.AttachGeneration,
            "Source error [network connection failed] ConnectException: Connection refused")));
        SwitchBackCommands.Apply(
            session.SwitchBack, session.SwitchBackEnabled, outage, SwitchBackCommands.FromRow(north), _now);
        actions.ClearCurrentResolvedUrl();
        _pool.SwitchToNextStream();
        await actions.SwitchToCurrentAsync(force: false, showStatus: null, move => move());
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        session.Handle(MediaEngineEvent.Error(session.Snapshot.AttachGeneration, "java.net.UnknownHostException"));
        _pool.RemoveCurrentStream();
        await actions.AttachCurrentFromPoolAsync();
        if (shownVideoAgain)
            session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        var played = attaches.ToList();

        // Act: the left playlist answers twice and the host returns if it is still asked to.
        _now += PlaybackPolicy.SwitchBackMinBackupDwell;
        session.SwitchBack.NoteProbe(playable: true, statusCode: 200, _now);
        session.SwitchBack.NoteProbe(playable: true, statusCode: 200, _now);
        var decision = session.SwitchBack.Next(_now);
        if (decision.Action == SwitchBackAction.SwitchBack)
            SwitchBackCommands.RestoreAndSwitchTo(_pool, decision.Candidate!);

        // Assert
        Assert.Equal("https://cdn.example.test/north/fresh.m3u8", played[^1]);
        Assert.Equal("https://cdn.example.test/north/fresh.m3u8", north.ResolvedM3U8Url);
        Assert.Equal(shownVideoAgain ? SwitchBackAction.Stop : SwitchBackAction.SwitchBack, decision.Action);
        Assert.Equal(played, attaches);
    }

    [Fact]
    public void TheWindowsPlayersNextButton_SaysTheViewerPressedIt()
    {
        // Arrange
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent;
        }

        var source = File.ReadAllText(Path.Combine(
            folder!.FullName, "VardyParty", "Platforms", "Windows", "WindowsVideoPlayerService.Session.cs"));

        // Act
        var click = source[source.IndexOf("nextButton.Click", StringComparison.Ordinal)..];
        var told = click.IndexOf("pool.NotifyViewerNavigation(next: true);", StringComparison.Ordinal);
        var asked = click.IndexOf("chrome.RequestNextStreamAsync()", StringComparison.Ordinal);

        // Assert
        Assert.InRange(told, 0, asked);
    }
}
