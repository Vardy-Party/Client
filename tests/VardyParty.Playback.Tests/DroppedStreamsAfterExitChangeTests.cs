using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Client#493: a row the player dropped is given back to be tested again after an exit change, and the
/// switch-back check asks for a new link before it probes.
/// </summary>
public class DroppedStreamsAfterExitChangeTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LocalServiceConnection _connection = new();

    // ---- unit: what the pool gives back ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARowDroppedOnALinkFromAnEarlierExit_IsGivenOnce(bool droppedBeforeTheChange)
    {
        // Arrange
        var rows = new[] { Row(1), Row(2) };
        var pool = Pool(rows);
        if (!droppedBeforeTheChange)
            _connection.NoteExitChanged();
        pool.RemoveCurrentStream();
        if (droppedBeforeTheChange)
            _connection.NoteExitChanged();

        // Act
        var first = pool.TakeDroppedUnderEarlierExit();
        var second = pool.TakeDroppedUnderEarlierExit();

        // Assert
        Assert.Equal([rows[0].Stream], first);
        Assert.Empty(second);
    }

    [Fact]
    public void ARowDroppedOnALinkFromThisExit_IsNotGiven()
    {
        // Arrange
        _connection.NoteExitChanged();
        var pool = Pool(Row(1), Row(2));

        // Act
        pool.RemoveCurrentStream();

        // Assert
        Assert.Empty(pool.TakeDroppedUnderEarlierExit());
    }

    [Fact]
    public void TheMarksThatDroppedARow_NoLongerCount()
    {
        // Arrange
        var rows = new[] { Row(1), Row(2) };
        var feed = rows[0].ResolvedM3U8Url!;
        var pool = Pool(rows);
        pool.MarkTriedInCycle(rows[0], feed, "no picture");
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();

        // Act
        pool.TakeDroppedUnderEarlierExit();

        // Assert
        Assert.Null(pool.FailedFeedReason(feed));
        Assert.False(pool.IsSkippedInCycle(rows[0]));
    }

    [Fact]
    public void ARowThePoolHoldsAgain_IsLeftOut()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row, Row(2));
        pool.RemoveRow(row);
        pool.AddHealthyStream(row);

        // Act
        _connection.NoteExitChanged();

        // Assert
        Assert.Empty(pool.TakeDroppedUnderEarlierExit());
    }

    [Fact]
    public void ANewGame_ForgetsWhatWasDropped()
    {
        // Arrange
        var pool = Pool(Row(1), Row(2));
        pool.RemoveCurrentStream();

        // Act
        pool.Initialize("Fictional League", "Home United", "Away City");
        _connection.NoteExitChanged();

        // Assert
        Assert.Empty(pool.TakeDroppedUnderEarlierExit());
    }

    [Fact]
    public void ADropAndAnExitChange_AreSaid()
    {
        // Arrange
        var pool = Pool(Row(1), Row(2));
        var said = 0;
        pool.DroppedStreamsChanged += () => said++;

        // Act
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();

        // Assert
        Assert.Equal(2, said);
    }

    [Fact]
    public void ARowTestedUnderAnExit_IsGivenAgainAtTheNextOne()
    {
        // Arrange
        var rows = new[] { Row(1), Row(2) };
        var pool = Pool(rows);
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();
        pool.TakeDroppedUnderEarlierExit();

        // Act
        _connection.NoteExitChanged();

        // Assert
        Assert.Equal([rows[0].Stream], pool.TakeDroppedUnderEarlierExit());
    }

    [Fact]
    public void TheMarkOnAnAddressTheEntryWasNotListedUnder_NoLongerCountsEither()
    {
        // Arrange: a fresh link failed at another address than the one the row joined with.
        var rows = new[] { Row(1), Row(2) };
        var pool = Pool(rows);
        pool.MarkTriedInCycle(rows[0], Fresh(1), "no picture");
        pool.RemoveCurrentStream();
        _connection.NoteExitChanged();

        // Act
        pool.TakeDroppedUnderEarlierExit();

        // Assert
        Assert.Null(pool.FailedFeedReason(Fresh(1)));
    }

    [Fact]
    public void Rule_ARetestedRow_TakesItsListedPlaceWhenTheGameIsFollowingAnOrder()
    {
        // Arrange: the game was searched again after an exit change, so it follows the listed order.
        var pool = Pool(Row(1), Row(2));
        _connection.NoteExitChanged();
        pool.Initialize("Fictional League", "Home United", "Away City");
        var first = Row(1);
        pool.AddHealthyStream(first);
        pool.AddHealthyStream(Row(2));
        pool.RemoveRow(first);

        // Act
        pool.AddHealthyStream(first);

        // Assert
        Assert.Same(first, pool.GetHealthyStreams()[0]);
    }

    // ---- unit: the switch-back probe ----

    [Fact]
    public async Task ALinkFromThisExit_IsProbedAsItIs()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var candidate = SwitchBackCommands.FromRow(row)!;
        var inner = Inner(_ => new SwitchBackProbeResult(true, 200));
        var sut = new ExitAwareSwitchBackProbe(inner, pool, NoResolve);

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.True(result.Playable);
        Assert.Null(result.Renewed);
    }

    [Fact]
    public async Task ALinkFromAnEarlierExit_IsAskedForAgainBeforeItIsProbed()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var candidate = SwitchBackCommands.FromRow(row)!;
        _connection.NoteExitChanged();
        var probed = new List<string>();
        var inner = Inner(c =>
        {
            probed.Add(c.PlaylistUrl);
            return new SwitchBackProbeResult(true, 200);
        });
        var fresh = Fresh(1);
        var sut = new ExitAwareSwitchBackProbe(inner, pool, Resolves(fresh));

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.Equal([fresh], probed);
        Assert.Equal(fresh, result.Renewed!.PlaylistUrl);
        Assert.Equal(_connection.ExitGeneration, result.Renewed.ResolvedUnderExit);
    }

    [Theory]
    [InlineData(true)] // no link to be had
    [InlineData(false)] // the row has left the pool
    public async Task WithoutANewLink_TheOldOneIsNotProbed(bool noLink)
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row, Row(2));
        var candidate = SwitchBackCommands.FromRow(row)!;
        _connection.NoteExitChanged();
        if (!noLink)
            pool.RemoveRow(row);
        var inner = _fixture.GetMock<ISwitchBackProbe>();
        var sut = new ExitAwareSwitchBackProbe(inner.Object, pool,
            (_, _) => Task.FromResult<string?>(noLink ? null : Fresh(1)));

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.Equal(SwitchBackProbeResult.Unreachable, result);
        inner.Verify(p => p.ProbeAsync(It.IsAny<SwitchBackCandidate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARowAlreadyHoldingALinkFromThisExit_IsNotAskedFor()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var candidate = SwitchBackCommands.FromRow(row)!;
        _connection.NoteExitChanged();
        row.ResolvedM3U8Url = Fresh(1);
        row.ResolvedUnderExit = _connection.ExitGeneration;
        var sut = new ExitAwareSwitchBackProbe(
            Inner(_ => new SwitchBackProbeResult(true, 200)), pool, NoResolve);

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.Equal(Fresh(1), result.Renewed!.PlaylistUrl);
    }

    [Fact]
    public async Task ANewLinkThatCannotBeReached_IsKeptForTheNextCheck()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var candidate = SwitchBackCommands.FromRow(row)!;
        _connection.NoteExitChanged();
        var inner = Inner(_ => throw new System.Net.Http.HttpRequestException("refused"));
        var sut = new ExitAwareSwitchBackProbe(inner, pool, Resolves(Fresh(1)));

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.False(result.Playable);
        Assert.Equal(Fresh(1), result.Renewed!.PlaylistUrl);
    }

    [Fact]
    public async Task AnAnswerForANewLink_LeavesThePoolRowAlone_UntilTheSwitchBack()
    {
        // Arrange: the switch-back may be cancelled while the link is asked for, and the row picked.
        var row = Row(1);
        var backup = Row(2);
        var pool = Pool(row, backup);
        var candidate = SwitchBackCommands.FromRow(row)!;
        var old = row.ResolvedM3U8Url;
        _connection.NoteExitChanged();
        var headers = _fixture.Create<Dictionary<string, string>>();
        var segments = _fixture.Create<List<string>>();
        var sut = new ExitAwareSwitchBackProbe(Inner(_ => new SwitchBackProbeResult(true, 200)), pool,
            (asked, _) =>
            {
                asked.ResolvedM3U8Url = Fresh(1);
                asked.ResolvedUnderExit = _connection.ExitGeneration;
                asked.RequestHeaders = headers;
                asked.RewrittenSegments = segments;
                return Task.FromResult<string?>(Fresh(1));
            });

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);
        var before = (row.ResolvedM3U8Url, row.RequestHeaders);
        pool.SwitchToRow(backup); // a channel still on screen is left as it is (Client#521)
        SwitchBackCommands.RestoreAndSwitchTo(pool, result.Renewed!);

        // Assert
        Assert.Equal((old, null), before);
        Assert.Equal(Fresh(1), row.ResolvedM3U8Url);
        Assert.Same(headers, row.RequestHeaders);
        Assert.Same(segments, row.RewrittenSegments);
    }

    [Fact]
    public async Task Rule_AnExitChangeDuringTheDwell_AsksForANewLinkBeforeReturning()
    {
        // Arrange: two good probes of the old link, then the exit changes while the dwell runs out.
        var row = Row(1);
        var pool = Pool(row, Row(2));
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        session.Arm(SwitchBackCommands.FromRow(row, 720)!, now);
        session.NoteBackupHeight(1080, now);
        var probed = new List<string>();
        var sut = new ExitAwareSwitchBackProbe(
            Inner(c =>
            {
                probed.Add(c.PlaylistUrl);
                return new SwitchBackProbeResult(true, 200);
            }),
            pool,
            Resolves(Fresh(1)));
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var returned = new List<string>();

        // Act
        await SwitchBackLoop.RunAsync(
            session,
            sut.ProbeAsync,
            (candidate, _, _) =>
            {
                returned.Add(candidate.PlaylistUrl);
                done.Cancel();
                return Task.CompletedTask;
            },
            delay: (wait, _) =>
            {
                now += wait;
                if (session.ConsecutiveGood >= SwitchBackSession.ConsecutiveGoodRequired && probed.Count == 2)
                    _connection.NoteExitChanged();
                return Task.CompletedTask;
            },
            clock: () => now,
            cancellationToken: done.Token,
            outdated: sut.IsOutdated);

        // Assert
        Assert.Equal([Fresh(1)], returned);
        Assert.Equal([Fresh(1), Fresh(1)], probed.Skip(2));
    }

    // ---- business rule: what an earlier exit showed does not count ----

    [Fact]
    public void Rule_AGoodProbeThroughAnEarlierExit_DoesNotCountForTheNewLink()
    {
        // Arrange
        var row = Row(1);
        var now = _fixture.Create<DateTimeOffset>();
        var session = new SwitchBackSession();
        var arm = session.Arm(SwitchBackCommands.FromRow(row, 1080)!, now);
        session.NoteProbe(arm, new SwitchBackProbeResult(true, 200, "1|a.ts"), now);
        var renewed = session.Candidate! with { PlaylistUrl = Fresh(1) };

        // Act
        var decision = session.NoteProbe(
            arm, new SwitchBackProbeResult(true, 200, "2|b.ts") { Renewed = renewed }, now);

        // Assert
        Assert.Equal(SwitchBackAction.Wait, decision.Action);
        Assert.Equal(1, session.ConsecutiveGood);
        Assert.Equal(Fresh(1), session.Candidate!.PlaylistUrl);
    }

    private EnrichedStream Row(int channel) => _fixture.Build<EnrichedStream>()
        .OmitAutoProperties()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{channel}")
            .With(s => s.Channel, $"channel {channel}")
            .Create())
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/old.m3u8")
        .With(e => e.ResolvedUnderExit, _connection.ExitGeneration)
        .Create();

    private static string Fresh(int channel) => $"https://cdn.example.test/{channel}/new.m3u8";

    private StreamSwitchingService Pool(params EnrichedStream[] rows)
    {
        var pool = new StreamSwitchingService(logger: null, _connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        foreach (var row in rows)
            pool.AddHealthyStream(row);
        return pool;
    }

    private ISwitchBackProbe Inner(Func<SwitchBackCandidate, SwitchBackProbeResult> answer)
    {
        var probe = _fixture.GetMock<ISwitchBackProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<SwitchBackCandidate>(), It.IsAny<CancellationToken>()))
            .Returns((SwitchBackCandidate c, CancellationToken _) => Task.FromResult(answer(c)));
        return probe.Object;
    }

    private static Task<string?> NoResolve(EnrichedStream row, CancellationToken token) =>
        throw new InvalidOperationException("No link was wanted");

    /// <summary>A resolve that stamps the row, as the real one does.</summary>
    private ResolveFreshPlaybackUrlAsync Resolves(string url) => (row, _) =>
    {
        row.ResolvedM3U8Url = url;
        row.ResolvedUnderExit = _connection.ExitGeneration;
        return Task.FromResult<string?>(url);
    };
}
