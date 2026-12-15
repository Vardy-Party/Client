using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Streaming;
using VardyParty.Streaming.Tests.Timeline;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Unit tier: the <see cref="V2HarvestSession"/> reuse decision table. A harvest is reusable
/// only for the page it was minted for, the route (VPN or direct) and LocalService identity it
/// was minted under, and only for <see cref="V2HarvestSession.VerdictMemory"/> after it finished.
/// </summary>
public sealed class V2HarvestReuseDecisionTests
{
    private const string ServiceA = "http://127.0.0.1:5070|machine-a|0";
    private const string ServiceB = "http://127.0.0.1:5070|machine-b|0";

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private string NewPage() => $"https://page.example.test/{_fixture.Create<Guid>():N}";

    private static V2PlayEvent Chip(string label) => new()
    {
        Type = "chip",
        Label = label,
        Url = $"https://stream.example.test/{label.Replace(' ', '-')}.m3u8",
        RewrittenSegments = [$"https://cdn.example.test/{label.Replace(' ', '-')}.exe?_s2=1"]
    };

    private static LocalServiceUnavailableException Fault() =>
        new(LocalServiceUnavailableReason.ServiceError, "POST /v2 returned 500");

    public enum Ending { Running, Done, Faulted }

    private static V2HarvestSession Harvest(MilestoneClock clock, Ending ending, bool withPlaylist, bool wantsVpn = true)
    {
        var harvest = new V2HarvestSession(clock) { WantsVpn = wantsVpn, ServiceIdentity = ServiceA };
        harvest.Apply(new V2PlayEvent { Type = "chips", Streams = ["Chip A", "Chip B"] });
        if (withPlaylist)
            harvest.Apply(Chip("Chip A"));
        if (ending == Ending.Done)
            harvest.Complete(failed: false);
        else if (ending == Ending.Faulted)
            harvest.Fail(Fault());
        return harvest;
    }

    // ending, withPlaylist, ageSeconds since it ended (or since it started when running), same route, same service, reusable
    [Theory]
    [InlineData(Ending.Running, true, 300, true, true, true)]   // still running: one Chrome session for the page
    [InlineData(Ending.Done, true, 0, true, true, true)]        // just finished, nothing changed
    [InlineData(Ending.Done, true, 59, true, true, true)]       // inside the documented 60s
    [InlineData(Ending.Done, true, 60, true, true, false)]      // age: bounded, even fault-free with a playlist
    [InlineData(Ending.Done, true, 3600, true, true, false)]    // age: never "forever"
    [InlineData(Ending.Faulted, true, 59, true, true, true)]    // inside the window, faulted but with a playlist
    [InlineData(Ending.Faulted, true, 61, true, true, false)]
    [InlineData(Ending.Done, false, 30, true, true, true)]      // a finished miss answers from its verdicts for a while
    [InlineData(Ending.Done, false, 61, true, true, false)]
    [InlineData(Ending.Done, true, 1, false, true, false)]      // route: the VPN wish flipped
    [InlineData(Ending.Done, true, 1, true, false, false)]      // identity: another LocalService instance
    [InlineData(Ending.Done, true, 1, false, false, false)]
    [InlineData(Ending.Running, true, 1, false, true, false)]   // even a running harvest is for its route...
    [InlineData(Ending.Running, true, 1, true, false, false)]    // ...and its LocalService
    public void CanReuseFor_DecisionTable(Ending ending, bool withPlaylist, int ageSeconds, bool sameRoute, bool sameService, bool expected)
    {
        // Arrange
        var clock = new MilestoneClock(Start);
        var page = NewPage();
        var harvest = Harvest(clock, ending, withPlaylist, wantsVpn: true);
        clock.Advance(TimeSpan.FromSeconds(ageSeconds));

        // Act
        var reusable = harvest.CanReuseFor(page, page, wantsVpn: sameRoute, serviceIdentity: sameService ? ServiceA : ServiceB);

        // Assert
        if (reusable != expected)
            Assert.Fail($"{ending} playlist={withPlaylist} age={ageSeconds}s sameRoute={sameRoute} sameService={sameService}: expected {expected}, got {reusable}");
    }

    [Fact]
    public void CanReuseFor_RetiredCancelledOrOtherPage_IsNeverReusable()
    {
        // Arrange
        var clock = new MilestoneClock(Start);
        var page = NewPage();
        var retired = Harvest(clock, Ending.Done, withPlaylist: true);
        retired.Retire();
        var cancelled = Harvest(clock, Ending.Running, withPlaylist: true);
        cancelled.Cancel();
        var live = Harvest(clock, Ending.Done, withPlaylist: true);

        // Act
        var results = new[]
        {
            retired.CanReuseFor(page, page, true, ServiceA),
            cancelled.CanReuseFor(page, page, true, ServiceA),
            live.CanReuseFor(page, NewPage(), true, ServiceA),
        };

        // Assert
        Assert.All(results, Assert.False);
    }

    [Fact]
    public void CompletedAge_IsNullWhileRunning_AndCountsFromTheEndOfTheHarvest()
    {
        // Arrange
        var clock = new MilestoneClock(Start);
        var running = Harvest(clock, Ending.Running, withPlaylist: true);
        var finished = Harvest(clock, Ending.Done, withPlaylist: true);

        // Act
        clock.Advance(TimeSpan.FromSeconds(42));

        // Assert
        Assert.Null(running.CompletedAge);
        Assert.Equal(TimeSpan.FromSeconds(42), finished.CompletedAge);
    }

    [Fact]
    public void CanReuseFor_TwoArgument_StillBoundsAFaultFreeHarvestWithAPlaylist()
    {
        // Arrange - callers without a route or service in hand (remote compute) get the age bound too.
        var clock = new MilestoneClock(Start);
        var page = NewPage();
        var harvest = Harvest(clock, Ending.Done, withPlaylist: true);
        var soon = harvest.CanReuseFor(page, page);

        // Act
        clock.Advance(V2HarvestSession.VerdictMemory);
        var later = harvest.CanReuseFor(page, page);

        // Assert
        Assert.True(soon);
        Assert.False(later);
    }
}
