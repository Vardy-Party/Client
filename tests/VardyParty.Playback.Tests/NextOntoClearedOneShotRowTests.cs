using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using VardyParty.Kernel;
using VardyParty.Ports;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Next onto a one-shot row: the row is handed to the player with no URL, and the player
/// has to resolve it. A host that skips rows without a URL leaves the old picture up.
/// </summary>
public class NextOntoClearedOneShotRowTests
{
    private const string FreshUrl = "https://edge.northgate.test/direct/fresh.m3u8";

    private static EnrichedStream Row(string channel, string? resolvedUrl) => new()
    {
        Stream = new StreamModel { Url = $"https://{channel}.northgate.test/match", Channel = channel },
        Status = StreamResolutionStatus.Healthy,
        ResolvedM3U8Url = resolvedUrl,
        RewrittenSegments = ["https://cdn.northgate.test/seg.exe?_s2=1"],
    };

    [Fact]
    public void AOneShotRowWithNoUrl_IsPlannedForAFreshResolve()
    {
        // Arrange
        var row = Row("channel-north", resolvedUrl: null);

        // Act
        var plan = PlaybackUrlReusePolicy.PlanSwitch(row, DateTimeOffset.UtcNow);

        // Assert
        Assert.Equal(PlaybackSwitchKind.ResolveFresh, plan.Kind);
    }

    [Fact]
    public async Task NextOntoAClearedRow_ResolvesItAndAttachesTheFreshUrl()
    {
        // Arrange
        var pool = new StreamSwitchingService(logger: null, null);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(Row("channel-north", "https://edge.northgate.test/playing.m3u8"));
        var next = Row("channel-south", "https://edge.northgate.test/burned.m3u8");
        pool.AddHealthyStream(next);
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(2);
        var attaches = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (_, _) => Task.FromResult<string?>(FreshUrl),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });
        next.ResolvedM3U8Url = null; // what the orchestrator does before moving the index
        pool.SwitchToNextStream();

        // Act
        var switched = await actions.SwitchToCurrentAsync(false, null, run => run());

        // Assert
        Assert.True(switched);
        Assert.Equal([FreshUrl], attaches);
    }

    [Fact]
    public void TheLinuxPlayer_PlansTheSwitchBeforeItLooksForAUrl()
    {
        // Arrange
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json")))
            root = root.Parent;
        var source = File.ReadAllText(
            Path.Combine(root!.FullName, "VardyParty.Linux", "Services", "LinuxVideoPlayerService.cs"));

        // Act
        var start = source.IndexOf("private async Task TrySwitchToCurrentStreamAsync", StringComparison.Ordinal);
        var plan = source.IndexOf("PlaybackUrlReusePolicy.PlanSwitch(", start, StringComparison.Ordinal);
        var beforePlan = source[start..plan];

        // Assert
        Assert.DoesNotContain("ResolvedM3U8Url", beforePlan);
    }
}
