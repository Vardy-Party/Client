using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace VardyParty.Streaming.Tests.Timeline;

/// <summary>
/// Viewer-first finding-streams business rules on a mocked timeline (TCP block, slow LS,
/// v2 online at kickoff offsets). Shares <see cref="ProbeTimelineCollection"/> with the
/// probe-scheduling harness (no parallel runs).
/// </summary>
[Collection(nameof(ProbeTimelineCollection))]
public class ViewerFirstRulesTests(ITestOutputHelper output)
{
    public static TheoryData<string> CurrentCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in ViewerFirstScenarios.Current)
            data.Add(c.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(CurrentCases))]
    public async Task Current(string name)
    {
        // Arrange
        var probeCase = ViewerFirstScenarios.ByName(name)
            ?? throw new System.InvalidOperationException($"Unknown viewer-first case {name}");

        // Act
        var timeline = await ProbeTimelineHarness.RunAsync(probeCase.Scenario());

        // Assert
        output.WriteLine(
            $"{name}: first play={(timeline.FirstPlay is { } fp ? $"{fp.Key}@{fp.At:0.#}s" : "none")}, " +
            $"{timeline.SettleCount} settles");
        var failures = probeCase.Expect
            .Select(e => (e, Why: e.Check(timeline)))
            .Where(x => x.Why is not null)
            .Select(x => $"  - {x.e.Description}: {x.Why}")
            .ToList();
        Assert.True(
            failures.Count == 0,
            $"{name} [{probeCase.Rules}]\n{string.Join("\n", failures)}\n\n{timeline.Render()}");
    }

    [Fact]
    public void NoOpenGaps()
    {
        // Arrange
        var gaps = ViewerFirstScenarios.Gaps;

        // Act
        var open = gaps.Select(g => g.Name).ToList();

        // Assert
        Assert.Empty(open);
    }
}
