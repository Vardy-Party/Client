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
/// Dropping the channel the viewer is on never moves onto one already tried this cycle, also past
/// the last number (Client#514; docs/STREAM_PLAYBACK_RULES.md "Channel numbers" rule 3).
/// </summary>
public class RemovalNeverReopensATriedChannelTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private readonly PlaybackSessionController _session = new();
    private readonly List<string> _attaches = [];

    private EnrichedStream Row(string name, string? feed = null, string page = "one") => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://pages-{page}.example.test/match")
            .With(s => s.Channel, name)
            .With(s => s.PlayerStream, name)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{feed ?? name}/index.m3u8")
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .Without(e => e.ResolvedUnderVpn)
        .Without(e => e.Health)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Create();

    private IReadOnlyList<EnrichedStream> Listed(params string[] names)
    {
        var rows = names.Select(name => Row(name)).ToList();
        foreach (var row in rows)
            _pool.AddHealthyStream(row);
        return rows;
    }

    private void Tried(EnrichedStream row) => _pool.MarkTriedInCycle(row, null, "Couldn't switch");

    private List<int> IndexChanges()
    {
        var indexes = new List<int>();
        _pool.CurrentStreamIndexChanged.Subscribe(indexes.Add);
        indexes.Clear();
        return indexes;
    }

    // ---- unit ----

    [Theory]
    [InlineData(2, 0, 1)]
    [InlineData(1, 2, 0)]
    public void DroppingTheCurrentChannel_MovesPastATriedOne(int current, int tried, int expected)
    {
        // Arrange
        var rows = Listed("north", "south", "east");
        _pool.SwitchToStream(current);
        Tried(rows[tried]);
        var indexes = IndexChanges();

        // Act
        _pool.RemoveRow(rows[current]);

        // Assert
        Assert.Same(rows[expected], _pool.GetCurrentStream());
        Assert.Equal(_pool.GetHealthyStreams().ToList().IndexOf(rows[expected]), Assert.Single(indexes));
    }

    [Fact]
    public void DroppingTheCurrentChannel_WithEveryOtherTried_SelectsNothingToAttach()
    {
        // Arrange
        var rows = Listed("north", "south", "east");
        _pool.SwitchToStream(2);
        Tried(rows[0]);
        Tried(rows[1]);
        var indexes = IndexChanges();

        // Act
        _pool.RemoveRow(rows[2]);

        // Assert
        Assert.Empty(indexes);
        Assert.Same(rows[0], _pool.GetCurrentStream());
        Assert.Equal(2, _pool.GetHealthyStreams().Count);
    }

    [Fact]
    public void DroppingAChannelThatIsNotCurrent_GivesItsNumberToItsDuplicate_WithoutAnIndexChange()
    {
        // Arrange: south hides a duplicate from another page.
        var rows = Listed("north", "south");
        var duplicate = Row("west", feed: "south", page: "two");
        _pool.AddHealthyStream(duplicate);
        var indexes = IndexChanges();

        // Act
        _pool.RemoveRow(rows[1]);

        // Assert
        Assert.Equal([rows[0], duplicate], _pool.GetHealthyStreams());
        Assert.Same(rows[0], _pool.GetCurrentStream());
        Assert.Empty(indexes);
    }

    // ---- business rules ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChannelDroppedUnderTheViewer_NeverBringsBackATriedOne(bool anotherUntried)
    {
        // Arrange: north was tried; the viewer is on the last channel, and the host attaches on
        // each index change.
        var rows = Listed("north", "south", "east");
        if (!anotherUntried)
            Tried(rows[1]);
        _pool.SwitchToStream(2);
        _session.BeginAttach(rows[2].ResolvedM3U8Url!, usedCachedUrl: false);
        _session.Handle(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(rows[2]);
        Tried(rows[0]);
        var actions = new PlaybackPoolCommandActions(
            _session,
            _pool,
            resolveFresh: null,
            (url, _, _) => _attaches.Add(url),
            _ => { });
        var switched = Task.CompletedTask;
        IndexChanges();
        using var host = _pool.CurrentStreamIndexChanged.Subscribe(_ =>
            switched = actions.SwitchToCurrentAsync(force: false, showStatus: null, action => action()));
        await switched;
        _attaches.Clear();

        // Act
        _pool.RemoveRow(rows[2]);
        await switched;

        // Assert
        Assert.Equal(anotherUntried ? [rows[1].ResolvedM3U8Url!] : [], _attaches);
    }
}
