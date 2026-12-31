using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

public class CdnRecheckStatusTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(30, 120, "30s")]
    [InlineData(300, 120, "2 min")]
    [InlineData(null, 600, "10 min")]
    [InlineData(-5, null, "0s")]
    public void Line_SaysEveryRowAndTheNearestNextCheck(int? firstSeconds, int? secondSeconds, string next)
    {
        // Arrange
        var now = _fixture.Create<DateTime>();
        var rows = _fixture.Create<int>();
        DateTime? first = firstSeconds is { } a ? now.AddSeconds(a) : null;
        DateTime? second = secondSeconds is { } b ? now.AddSeconds(b) : null;

        // Act
        var line = CdnRecheckStatus.Line(rows, now, first, second);

        // Assert
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: {rows} stream(s), next check in {next}", line);
    }

    [Fact]
    public void Line_NothingWaiting_IsNull()
    {
        // Arrange
        var now = _fixture.Create<DateTime>();

        // Act
        var line = CdnRecheckStatus.Line(_fixture.Create<int>(), now, null, null);

        // Assert
        Assert.Null(line);
    }
}
