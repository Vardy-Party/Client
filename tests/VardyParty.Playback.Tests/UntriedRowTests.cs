using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>What is left to try: by Next, or once the current row is removed (Client#517).</summary>
public class UntriedRowTests
{
    private const string PageOne = "https://pages-one.example.test/match";
    private const string PageTwo = "https://pages-two.example.test/match";
    private const string Playlist = "https://cdn.example.test/north/index.m3u8";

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

    [Fact]
    public void AHiddenDuplicate_IsLeftAfterRemovalButIsNotSomewhereForNextToGo()
    {
        // Arrange
        _pool.AddHealthyStream(Row(PageOne, "North", Playlist));
        _pool.AddHealthyStream(Row(PageTwo, "West", Playlist));

        // Act
        var next = _pool.HasUntriedOther();
        var afterRemoval = _pool.HasUntriedAfterRemovingCurrent();

        // Assert
        Assert.False(next);
        Assert.True(afterRemoval);
    }

    [Theory]
    [InlineData(PageTwo, "West")]
    [InlineData(PageOne, "North")]
    public void ChannelOf_FindsTheEntryThatHidesOrReplacedARow(string page, string chip)
    {
        // Arrange: a hidden duplicate, or a newer answer that took the row's number.
        var first = Row(PageOne, "North", Playlist);
        _pool.AddHealthyStream(Row(PageOne, "South", "https://cdn.example.test/south/index.m3u8"));
        _pool.AddHealthyStream(first);
        var other = Row(page, chip, page == PageOne ? "https://cdn.example.test/again/index.m3u8" : Playlist);
        _pool.AddHealthyStream(other);
        var entry = _pool.GetHealthyStreams()[1];

        // Act
        var found = _pool.ChannelOf(ReferenceEquals(entry, first) ? other : first);

        // Assert
        Assert.Same(entry, found);
    }

    [Fact]
    public void ChannelOf_ARowThatLeftThePool_IsNull()
    {
        // Arrange
        var row = Row(PageOne, "North", Playlist);
        _pool.AddHealthyStream(row);
        _pool.RemoveCurrentStream();

        // Act
        var found = _pool.ChannelOf(row);

        // Assert
        Assert.Null(found);
    }

    [Theory]
    [InlineData(true, PlaybackEffectKind.AdvanceToNext)]
    [InlineData(false, PlaybackEffectKind.CloseSession)]
    public void ARemovedRow_AsksWhatIsLeftAfterRemoval(bool leftAfterRemoval, PlaybackEffectKind expected)
    {
        // Arrange: Next has nowhere to go, whatever removing the row would leave.
        var session = new PlaybackSessionController();
        session.ConfigureCycleTracking(null, null, () => false);
        session.UntriedAfterRemovalProvider = () => leftAfterRemoval;
        session.HealthyStreamCountProvider = () => 2;
        session.BeginAttach(Playlist, usedCachedUrl: false);

        // Act
        var effects = session.Handle(MediaEngineEvent.UserReportBad(_fixture.Create<string>()));

        // Assert
        Assert.Equal(expected, effects.Last().Kind);
    }

    [Fact]
    public void ASlowStreamWithNowhereForNextToGo_IsNotLeft()
    {
        // Arrange: only a hidden duplicate is untried, so leaving would move nowhere.
        var now = _fixture.Create<System.DateTimeOffset>();
        var session = new PlaybackSessionController(clock: () => now) { HealthyStreamCountProvider = () => 2 };
        session.ConfigureCycleTracking(null, null, () => false);
        session.UntriedAfterRemovalProvider = () => true;
        session.BeginAttach(Playlist, usedCachedUrl: false);
        var left = false;

        // Act
        for (var tick = 0; tick < 40; tick++)
        {
            now += System.TimeSpan.FromSeconds(1);
            left |= session.Handle(MediaEngineEvent.StallCheck(session.Snapshot.AttachGeneration)).Any(e => e.Kind == PlaybackEffectKind.AdvanceToNext);
        }

        // Assert
        Assert.False(left);
        Assert.False(session.IsLeavingSlowStream);
    }
}
