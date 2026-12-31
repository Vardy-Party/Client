using System;
using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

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
        var rows = _fixture.CreateMany<StreamModel>().ToList();
        DateTime? first = firstSeconds is { } a ? now.AddSeconds(a) : null;
        DateTime? second = secondSeconds is { } b ? now.AddSeconds(b) : null;

        // Act
        var line = CdnRecheckStatus.Line(rows, now, first, second);

        // Assert
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: {rows.Count} stream(s), next check in {next}", line);
    }

    [Fact]
    public void Line_ARowListedTwice_CountsOnce()
    {
        // Arrange
        var now = _fixture.Create<DateTime>();
        var row = _fixture.Create<StreamModel>();

        // Act
        var line = CdnRecheckStatus.Line([row, row], now, now.AddMinutes(2));

        // Assert
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: 1 stream(s), next check in 2 min", line);
    }

    [Fact]
    public void Line_NothingWaiting_IsNull()
    {
        // Arrange
        var now = _fixture.Create<DateTime>();

        // Act
        var line = CdnRecheckStatus.Line(_fixture.CreateMany<StreamModel>(), now, null, null);

        // Assert
        Assert.Null(line);
    }
}
