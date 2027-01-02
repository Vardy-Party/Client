using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Time.Testing;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#553 (docs/PROBE_SCHEDULING_RULES.md rule 7): a search LocalService says is still working is
/// not given up on; one that says nothing is.
/// </summary>
public class ProgressLinesKeepASearchBusinessRulesTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 2, 3, 0, 0, TimeSpan.Zero));

    private static V2PlayEvent Progress(string phase) =>
        V2Ndjson.ParseLine($$"""{"type":"progress","phase":"{{phase}}","elapsedSeconds":10}""")!;

    private void ReportFor(V2HarvestSession harvest, string phase, TimeSpan duration)
    {
        for (var at = TimeSpan.Zero; at < duration; at += Interval)
        {
            _time.Advance(Interval);
            harvest.Apply(Progress(phase));
        }
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("resolving")]
    public async Task ASearchStillReporting_IsWaitedForPastTheSeedWaitAndItsCap(string phase)
    {
        // Arrange
        var harvest = new V2HarvestSession(_time);
        var chip = _fixture.Create<string>();
        var seed = harvest.WaitForAsync(null, CancellationToken.None);
        ReportFor(harvest, phase, V2HarvestSession.DefaultHarvestHardCap * 2);
        var givenUp = seed.IsCompleted;

        // Act
        harvest.Apply(new V2PlayEvent { Type = "chips", Streams = [chip] });
        var answer = await seed.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.False(givenUp);
        Assert.Equal(chip, Assert.Single(answer!.Streams!));
    }

    [Fact]
    public async Task ASilentSearch_IsGivenUpAtTheSeedWait()
    {
        // Arrange
        var harvest = new V2HarvestSession(_time);
        var seed = harvest.WaitForAsync(null, CancellationToken.None);

        // Act
        _time.Advance(harvest.ProbeReadyWait);

        // Assert
        var fault = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
            () => seed.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(LocalServiceUnavailableReason.CallTimeout, fault.Reason);
    }

    [Fact]
    public async Task ASearchThatStopsReporting_IsGivenUpOneWaitAfterItsLastLine()
    {
        // Arrange
        var harvest = new V2HarvestSession(_time);
        var seed = harvest.WaitForAsync(null, CancellationToken.None);
        ReportFor(harvest, "resolving", V2HarvestSession.DefaultHarvestHardCap);
        _time.Advance(harvest.ProbeReadyWait - TimeSpan.FromSeconds(1));
        var early = seed.IsCompleted;

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));

        // Assert
        Assert.False(early);
        await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => seed.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AChipWaiter_IsKeptWhileTheSearchReports_AndGivenUpOnceItIsSilent()
    {
        // Arrange: listed, but the chip itself is still to come.
        var harvest = new V2HarvestSession(_time);
        var chip = _fixture.Create<string>();
        harvest.Apply(new V2PlayEvent { Type = "chips", Streams = [chip] });
        var waiting = harvest.WaitForAsync(chip, CancellationToken.None);
        ReportFor(harvest, "resolving", harvest.ProbeReadyWait * 3);
        var whileReporting = waiting.IsCompleted;

        // Act
        _time.Advance(harvest.ProbeReadyWait);

        // Assert
        Assert.False(whileReporting);
        await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}