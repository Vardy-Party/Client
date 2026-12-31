using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Kernel.Tests;

/// <summary>Client#456: a link resolved through an earlier exit is asked for again, never attached.</summary>
public class PlaybackUrlExitReuseTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(1, 2, PlaybackSwitchKind.ResolveFresh)]
    [InlineData(2, 2, PlaybackSwitchKind.AttachCached)]
    [InlineData(null, 2, PlaybackSwitchKind.AttachCached)]
    [InlineData(1, null, PlaybackSwitchKind.AttachCached)]
    public void ASwitch_OntoALinkFromAnEarlierExit_ResolvesItAgain(int? resolved, int? now, PlaybackSwitchKind expected)
    {
        // Arrange
        var row = Row(resolved);

        // Act
        var plan = PlaybackUrlReusePolicy.PlanSwitch(row, DateTimeOffset.UtcNow, currentWantsVpn: true, currentExit: now);

        // Assert
        Assert.Equal(expected, plan.Kind);
    }

    [Fact]
    public void Next_OntoALinkFromAnEarlierExit_ResolvesOnAttach()
    {
        // Arrange
        var row = Row(1);

        // Act
        var next = FirstPlayOpenStrategy.PlanNextPrepare(row, DateTimeOffset.UtcNow, warmEntryReady: false, true, currentExit: 2);

        // Assert
        Assert.Equal(FirstPlayOpenStrategy.NextPrepareKind.ResolveFreshOnAttach, next);
    }

    private EnrichedStream Row(int? exit)
    {
        var row = new EnrichedStream
        {
            Stream = _fixture.Create<VardyParty.Kernel.Stream>(),
            ResolvedM3U8Url = "https://cdn.example.test/live.m3u8",
            ResolvedUnderVpn = true,
            ResolvedUnderExit = exit,
        };
        return row;
    }
}
