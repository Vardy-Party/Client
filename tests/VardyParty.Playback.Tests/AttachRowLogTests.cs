using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// An attach names its channel, row, chip and feed hash, so two rows on one feed can be proven
/// from a log without an address in it (Client#459).
/// </summary>
public class AttachRowLogTests
{
    private const string Token = "SECRETSIGNATURE99";
    private const string First = "https://cdn.example.test/north/index.m3u8?sig=" + Token;
    private const string Second = "https://cdn.example.test/south/index.m3u8?sig=" + Token;

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private EnrichedStream Row(string name, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Channel, name)
            .With(s => s.PlayerStream, name)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .Without(e => e.Health)
        .Create();

    [Fact]
    public void TheRowOnTheAttachedPlaylist_IsNamedWithItsFeed_AndNoAddress()
    {
        // Arrange
        var rows = new[] { Row("Channel North", First), Row("Channel South", Second) };

        // Act
        var line = AttachLogMessages.RowAttach(7, Second, rows, rows[0]);

        // Assert
        Assert.Contains("channel=2 row=Channel South chip=Channel South", line, StringComparison.Ordinal);
        Assert.Contains($"feed={AttachLogMessages.Feed(new Uri(Second))} switch=#7", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, line, StringComparison.Ordinal);
        Assert.DoesNotContain("://", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AFreshAddressNoRowHoldsYet_IsNamedForTheCurrentRow()
    {
        // Arrange
        var rows = new[] { Row("Channel North", First), Row("Channel South", Second) };

        // Act
        var line = AttachLogMessages.RowAttach(8, "https://cdn.example.test/new/index.m3u8", rows, rows[1]);

        // Assert
        Assert.Contains("channel=2 row=Channel South", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAddressThatDoesNotParse_IsNeverEchoed()
    {
        // Arrange
        var bad = "not a url " + Token;

        // Act
        var line = AttachLogMessages.RowAttach(9, bad, [], current: null);

        // Assert
        Assert.DoesNotContain(Token, line, StringComparison.Ordinal);
        Assert.Contains("source=(unparseable)", line, StringComparison.Ordinal);
    }
}
