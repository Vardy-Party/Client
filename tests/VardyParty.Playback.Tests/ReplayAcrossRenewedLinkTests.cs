using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// A newly asked link for the same stream can name another edge host or carry its token in the
/// path; what was watched on the old link is still not played again (Client#523).
/// </summary>
public class ReplayAcrossRenewedLinkTests
{
    private const string OldPlaylist = "https://edge-one.example.test/live/token-a/index.m3u8";
    private const string OtherHost = "https://edge-two.example.test/live/token-a/index.m3u8";
    private const string OtherToken = "https://edge-one.example.test/live/token-b/index.m3u8";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string chip, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, chip)
            .With(s => s.PlayerStream, chip)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    /// <summary>The attach every head opens: the row of the link gives the label and the key.</summary>
    private PlaylistReloadSession Attach(PlayedSegmentMemory memory, string playlist) =>
        new(row: PlaylistReloadRowName.ForUrl(_pool, playlist))
        {
            PlayedSegments = memory,
            StreamKey = PlaylistReloadRowName.KeyForUrl(_pool, playlist)
        };

    private static void Watch(PlaylistReloadSession attach, string playlist, int first, int count)
    {
        foreach (var number in Enumerable.Range(first, count))
            attach.NoteSegmentFetched(new Uri(new Uri(playlist), $"seg{number}.ts?token=old").ToString());
    }

    private static async Task<string> ServeAsync(PlaylistReloadSession attach, string playlist, int first, int count)
    {
        var body = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:6\n");
        body.Append("#EXT-X-MEDIA-SEQUENCE:").Append(first).Append('\n');
        foreach (var number in Enumerable.Range(first, count))
            body.Append("#EXTINF:6.0,\nseg").Append(number).Append(".ts?token=new\n");

        var outcome = await PlaylistReloadCoordinator.RunAsync(
            PlaylistReloadStrategies.Default,
            PlaylistReloadRequest.MidPlay(isFirstAttach: true, attach, attach.Row, playlistUrl: playlist),
            _ => Task.FromResult(PlaylistReloadFetchResult.FromHttp(200, Encoding.UTF8.GetBytes(body.ToString()))),
            CancellationToken.None);
        return Encoding.UTF8.GetString(outcome.Body);
    }

    [Theory]
    [InlineData(OtherHost)]
    [InlineData(OtherToken)]
    public async Task NewLinkForTheSameRow_ServesOnlyUnwatchedSegments(string renewed)
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        var north = Row("North", OldPlaylist);
        _pool.AddHealthyStream(north);
        Watch(Attach(memory, OldPlaylist), OldPlaylist, 100, 3);
        north.ResolvedM3U8Url = renewed;

        // Act
        var served = await ServeAsync(Attach(memory, renewed), renewed, 100, 5);

        // Assert
        Assert.DoesNotContain("seg102.ts", served, StringComparison.Ordinal);
        Assert.Contains("seg103.ts", served, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:103", served, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwitchBackOnANewLink_ServesOnlyUnwatchedSegments()
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        var north = Row("North", OldPlaylist);
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row("South", "https://edge-one.example.test/south/index.m3u8"));
        Watch(Attach(memory, OldPlaylist), OldPlaylist, 100, 3);
        var left = SwitchBackCommands.FromRow(north)! with { PlaylistUrl = OtherHost };
        _pool.SwitchToNextStream();
        SwitchBackCommands.RestoreAndSwitchTo(_pool, left);

        // Act
        var served = await ServeAsync(Attach(memory, OtherHost), OtherHost, 101, 4);

        // Assert
        Assert.DoesNotContain("seg102.ts", served, StringComparison.Ordinal);
        Assert.Contains("seg103.ts", served, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherRowWithTheSameSegmentNames_IsNotTrimmed()
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        _pool.AddHealthyStream(Row("North", OldPlaylist));
        _pool.AddHealthyStream(Row("South", OtherHost));
        Watch(Attach(memory, OldPlaylist), OldPlaylist, 100, 3);

        // Act
        var served = await ServeAsync(Attach(memory, OtherHost), OtherHost, 100, 5);

        // Assert
        Assert.Contains("seg100.ts", served, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("seg7.ts", true)]
    [InlineData("clip-0042.m4s", true)]
    [InlineData("stream.php", false)]
    [InlineData("live.mp4", false)]
    public void WasPlayed_OnAnotherHost_NeedsANumberedName(string name, bool played)
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        var stream = _fixture.Create<string>();
        memory.NoteSegment($"https://edge-one.example.test/a/{name}", stream);

        // Act
        var result = memory.WasPlayed($"https://edge-two.example.test/b/{name}", stream);

        // Assert
        Assert.Equal(played, result);
    }

    [Fact]
    public async Task ANameReusedInEveryDirectory_TrimsOnlyWhatWasFetched()
    {
        // Arrange: each segment is video1.ts in its own directory.
        var memory = new PlayedSegmentMemory();
        _pool.AddHealthyStream(Row("North", OldPlaylist));
        var playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:1001\n"
            + string.Concat(Enumerable.Range(1001, 4).Select(number => $"#EXTINF:6.0,\n{number}/video1.ts\n"));
        Attach(memory, OldPlaylist).NoteSegmentFetched(new Uri(new Uri(OldPlaylist), "1001/video1.ts").ToString());

        // Act
        var outcome = await PlaylistReloadCoordinator.RunAsync(
            PlaylistReloadStrategies.Default,
            PlaylistReloadRequest.MidPlay(isFirstAttach: true, Attach(memory, OldPlaylist), "North", playlistUrl: OldPlaylist),
            _ => Task.FromResult(PlaylistReloadFetchResult.FromHttp(200, Encoding.UTF8.GetBytes(playlist))),
            CancellationToken.None);
        var served = Encoding.UTF8.GetString(outcome.Body);

        // Assert
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:1002", served, StringComparison.Ordinal);
        Assert.Contains("1002/video1.ts", served, StringComparison.Ordinal);
        Assert.DoesNotContain("1001/video1.ts", served, StringComparison.Ordinal);
    }

    [Fact]
    public void WasPlayed_WithoutAStreamKey_MatchesHostAndPathOnly()
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        memory.NoteSegment("https://edge-one.example.test/a/seg7.ts");

        // Act
        var same = memory.WasPlayed("https://edge-one.example.test/a/seg7.ts", _fixture.Create<string>());
        var elsewhere = memory.WasPlayed("https://edge-two.example.test/a/seg7.ts");

        // Assert
        Assert.True(same);
        Assert.False(elsewhere);
    }

    [Fact]
    public void NoteSegment_ForgetsTheOldestNamesBeyondMaxIds()
    {
        // Arrange
        var memory = new PlayedSegmentMemory();
        var stream = _fixture.Create<string>();

        // Act
        foreach (var number in Enumerable.Range(0, PlayedSegmentMemory.MaxIds + 1))
            memory.NoteSegment($"https://edge-one.example.test/a/seg{number}.ts", stream);

        // Assert
        Assert.False(memory.WasPlayed("https://edge-two.example.test/a/seg0.ts", stream));
        Assert.True(memory.WasPlayed("https://edge-two.example.test/a/seg1.ts", stream));
    }

    [Fact]
    public void KeyForUrl_WithNoPool_IsNull()
    {
        // Arrange
        var link = _fixture.Create<Uri>().ToString();

        // Act
        var key = PlaylistReloadRowName.KeyForUrl(null, link);

        // Assert
        Assert.Null(key);
    }
}
