using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// An attach names its channel, row, chip and feed hash, the same way on every player, so two rows
/// on one feed can be proven from a log without an address in it (Client#459).
/// </summary>
public class AttachRowLogTests
{
    private const string Token = "SECRETSIGNATURE99";
    private const string First = "https://cdn.example.test/north/index.m3u8?sig=" + Token;
    private const string Second = "https://cdn.example.test/south/index.m3u8?sig=" + Token;

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string name, string playlist, string chip) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/" + name.Replace(' ', '-'))
            .With(s => s.Channel, name)
            .With(s => s.PlayerStream, chip)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .Without(e => e.Health)
        .Create();

    [Fact]
    public void TheRowOnTheAttachedPlaylist_IsNamedWithItsFeed_AndNoAddress()
    {
        // Arrange
        _pool.AddHealthyStream(Row("Channel North", First, string.Empty));
        _pool.AddHealthyStream(Row("Channel South", Second, string.Empty));

        // Act
        var line = AttachLogMessages.RowAttach(7, _pool, Second.ToUpperInvariant().Replace("HTTPS://CDN.EXAMPLE.TEST", "https://cdn.example.test"));

        // Assert
        Assert.Contains("channel=2 row=Channel South chip= ", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("://", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCurrentRowWins_WhenTwoHoldOneAddress()
    {
        // Arrange: a fresh play gave the current row the address another row holds.
        _pool.AddHealthyStream(Row("Channel North", First, string.Empty));
        var second = Row("Channel South", Second, string.Empty);
        _pool.AddHealthyStream(second);
        second.ResolvedM3U8Url = First;
        _pool.SwitchToStream(1);

        // Act
        var context = AttachLogMessages.ContextFor(8, _pool, First);

        // Assert
        Assert.Equal(2, context.Channel);
        Assert.Equal("Channel South", context.Row);
    }

    [Fact]
    public void AnAddressThatDoesNotParse_IsNeverEchoed()
    {
        // Arrange
        var bad = "not a url " + Token;

        // Act
        var line = AttachLogMessages.RowAttach(9, _pool, bad);

        // Assert
        Assert.DoesNotContain(Token, line, StringComparison.Ordinal);
        Assert.Contains("source=(unparseable)", line, StringComparison.Ordinal);
    }
}
