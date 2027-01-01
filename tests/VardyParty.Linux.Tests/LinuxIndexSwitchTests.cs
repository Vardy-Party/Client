using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Kernel;
using VardyParty.Linux.Services;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Linux.Tests;

/// <summary>
/// The Linux switch onto a row that still holds a reusable link goes through the shared duplicate
/// rule, so the feed on screen is never attached again (Client#521).
/// </summary>
public class LinuxIndexSwitchTests
{
    private const string OnScreen = "https://cdn.example.test/north/index.m3u8";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();
    private readonly PlaybackSessionController _session = new();
    private readonly List<(string Url, bool Cached)> _attaches = [];
    private readonly List<bool> _chrome = [];
    private LinuxIndexSwitch _sut = null!;

    private EnrichedStream Row(string channel, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, channel)
            .With(s => s.PlayerStream, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    private void Attach(string url, bool usedCachedUrl, bool force)
    {
        _sut.BeforeAttach();
        _attaches.Add((url, usedCachedUrl));
        _session.BeginAttach(url, usedCachedUrl, force);
    }

    private EnrichedStream PictureUpOnNorth(params EnrichedStream[] others)
    {
        var north = Row("English - Channel North", OnScreen);
        _pool.AddHealthyStream(north);
        foreach (var row in others)
            _pool.AddHealthyStream(row);
        var actions = new PlaybackPoolCommandActions(_session, _pool, resolveFresh: null, Attach, _ => { });
        _sut = new LinuxIndexSwitch(
            actions, _pool, _session, _chrome.Add, action => action(), NullLogger.Instance);
        _session.BeginAttach(OnScreen, usedCachedUrl: false);
        _session.Handle(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(north);
        return north;
    }

    [Theory]
    [InlineData("?token=2", false)]
    [InlineData("?token=2", true)]
    public async Task AReusableLinkOntoTheFeedOnScreen_IsNeverAttached(string token, bool onScreenAddressMoved)
    {
        // Arrange
        var south = Row("English - Channel South", "https://cdn.example.test/south/index.m3u8");
        var north = PictureUpOnNorth(south);
        south.ResolvedM3U8Url = OnScreen + token;
        if (onScreenAddressMoved)
            north.ResolvedM3U8Url = null;
        _pool.SwitchToStream(1);

        // Act
        await _sut.SwitchAsync();

        // Assert
        Assert.Empty(_attaches);
        Assert.Empty(_chrome);
        Assert.Same(north, _pool.GetCurrentStream());
    }

    [Fact]
    public async Task AReusableLinkOntoAFailedFeed_IsNeverAttached()
    {
        // Arrange
        var south = Row("English - Channel South", "https://cdn.example.test/south/index.m3u8");
        var north = PictureUpOnNorth(south);
        _pool.MarkTriedInCycle(null, "https://cdn.example.test/south/index.m3u8?token=1", "failed");
        _pool.SwitchToStream(1);

        // Act
        await _sut.SwitchAsync();

        // Assert
        Assert.Empty(_attaches);
        Assert.Same(north, _pool.GetCurrentStream());
    }

    [Fact]
    public async Task AReusableLinkToAnotherFeed_IsAttachedOnceAsACachedLinkWithTheSwitchShowing()
    {
        // Arrange
        var south = Row("English - Channel South", "https://cdn.example.test/south/index.m3u8");
        PictureUpOnNorth(south);
        _pool.SwitchToStream(1);

        // Act
        await _sut.SwitchAsync();

        // Assert
        Assert.Equal([(south.ResolvedM3U8Url!, true)], _attaches);
        Assert.Equal([true], _chrome);
        Assert.False(south.UnusedResolvedUrl);
    }

    [Fact]
    public void TheLinuxPlayer_SwitchesThroughTheTestedStep()
    {
        // Arrange
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent;
        }

        var source = File.ReadAllText(Path.Combine(folder!.FullName, "VardyParty.Linux", "Services", "LinuxVideoPlayerService.cs"));

        // Act
        var wired = source.Contains("await _indexSwitch.SwitchAsync()", StringComparison.Ordinal)
            && source.Contains("_indexSwitch.BeforeAttach();", StringComparison.Ordinal)
            && !source.Contains("PlaybackUrlReusePolicy.PlanSwitch", StringComparison.Ordinal);
        // Nothing ahead of the step may compare addresses and skip it.
        var start = source.IndexOf("private async Task TrySwitchToCurrentStreamAsync()", StringComparison.Ordinal);
        var toStep = source[start..source.IndexOf("await _indexSwitch.SwitchAsync()", start, StringComparison.Ordinal)];
        var unguarded = !toStep.Contains("ResolvedM3U8Url", StringComparison.Ordinal)
            && !toStep.Contains("CurrentUrl", StringComparison.Ordinal);

        // Assert
        Assert.True(wired);
        Assert.True(unguarded);
    }

    [Theory]
    [InlineData("public async Task RequestNextStreamAsync()", "_pool.NotifyViewerNavigation(next: true);", "await _onNextStreamRequested();")]
    [InlineData("public void RequestPreviousStream()", "_pool.NotifyViewerNavigation(next: false);", "_pool.SwitchPoolToPrevious();")]
    public void TheLinuxPlayersNextAndPrevious_SayTheViewerPressedThem(string method, string tells, string moves)
    {
        // Arrange
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "global.json")))
        {
            folder = folder.Parent;
        }

        var source = File.ReadAllText(Path.Combine(folder!.FullName, "VardyParty.Linux", "Services", "LinuxVideoPlayerService.cs"));

        // Act
        var body = source[source.IndexOf(method, StringComparison.Ordinal)..];
        var told = body.IndexOf(tells, StringComparison.Ordinal);
        var moved = body.IndexOf(moves, StringComparison.Ordinal);

        // Assert
        Assert.InRange(told, 0, moved);
    }
}
