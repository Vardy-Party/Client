using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

public class SameStreamPagesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private StreamModel Row() => _fixture.Build<StreamModel>().With(s => s.StreamStatus, string.Empty).Create();

    [Fact]
    public void APageAndChipCountsOnce_UntilCleared()
    {
        // Arrange
        var pages = new SameStreamPages();
        var row = Row();

        // Act
        pages.Add(row);
        pages.Add(row);
        var counted = pages.Count;
        pages.Clear();

        // Assert
        Assert.Equal(1, counted);
        Assert.Equal(0, pages.Count);
    }

    [Fact]
    public async Task AddsRacingClearsAndCounts_DoNotThrow()
    {
        // Arrange
        var pages = new SameStreamPages();
        var rows = Enumerable.Range(0, 200).Select(_ => Row()).ToArray();

        // Act
        var error = await Record.ExceptionAsync(() => Task.WhenAll(
            Task.Run(() => { foreach (var row in rows) pages.Add(row); }),
            Task.Run(() => { for (var i = 0; i < 200; i++) pages.Clear(); }),
            Task.Run(() => { for (var i = 0; i < 200; i++) _ = pages.Count; })));

        // Assert
        Assert.Null(error);
    }
}
