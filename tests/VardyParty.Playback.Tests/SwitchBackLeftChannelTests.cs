using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>A return is not made to a channel that is current again, whatever link it has now (Client#521).</summary>
public class SwitchBackLeftChannelTests
{
    private const string Old = "https://cdn.example.test/north/index.m3u8";
    private const string Fresh = "https://cdn.example.test/north/fresh.m3u8";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string chip, string playlist) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, chip)
            .With(s => s.PlayerStream, chip)
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, playlist)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    [Fact]
    public void RestoreAndSwitchTo_LeavesTheCurrentChannelOnTheLinkItHasNow()
    {
        // Arrange
        var north = Row("North", Old);
        _pool.AddHealthyStream(north);
        _pool.AddHealthyStream(Row("South", "https://cdn.example.test/south/index.m3u8"));
        var candidate = SwitchBackCommands.FromRow(north)!;
        north.ResolvedM3U8Url = Fresh;

        // Act
        var handled = SwitchBackCommands.RestoreAndSwitchTo(_pool, candidate);

        // Assert
        Assert.True(handled);
        Assert.Equal(Fresh, north.ResolvedM3U8Url);
    }

    [Theory]
    [InlineData("North", Fresh, false)]
    [InlineData("North", Old, true)]
    [InlineData("South", Fresh, true)]
    public void NoteShowingVideo_CancelsOnlyForTheLeftChannelOnANewerLink(string chip, string url, bool stillArmed)
    {
        // Arrange
        var session = new SwitchBackSession();
        session.Arm(SwitchBackCommands.FromRow(Row("North", Old))!, _fixture.Create<DateTimeOffset>());

        // Act
        SwitchBackCommands.NoteShowingVideo(session, Row(chip, url), url);

        // Assert
        Assert.Equal(stillArmed, session.IsArmed);
    }
}
