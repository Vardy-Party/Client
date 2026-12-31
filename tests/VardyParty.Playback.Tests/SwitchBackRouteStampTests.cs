using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// A switch-back returns to the URL that was left, so it also returns the VPN route that URL
/// was minted under. Without the stamp the route gate would attach it under the other route.
/// </summary>
public class SwitchBackRouteStampTests
{
    private const string FreshUrl = "https://edge.northgate.test/direct/fresh.m3u8";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static EnrichedStream Row(string channel, bool? resolvedUnderVpn) => new()
    {
        Stream = new StreamModel { Url = $"https://{channel}.northgate.test/match", Channel = channel },
        Status = StreamResolutionStatus.Healthy,
        ResolvedM3U8Url =
            $"https://edge.northgate.test/main/secure/{new string('a', 64)}/{DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()}/{channel}.m3u8",
        RewrittenSegments = ["https://cdn.northgate.test/seg.exe?_s2=1"],
        ResolvedUnderVpn = resolvedUnderVpn,
    };

    private static StreamSwitchingService Pool(LocalServiceConnection? connection, params EnrichedStream[] rows)
    {
        var pool = new StreamSwitchingService(logger: null, connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        foreach (var row in rows)
            pool.AddHealthyStream(row);
        return pool;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void RestoringARow_PutsBackTheRouteItsUrlWasResolvedUnder(bool? route)
    {
        // Arrange
        var row = Row("channel-north", route);
        var pool = Pool(connection: null, row, Row("channel-south", route));
        var candidate = SwitchBackCommands.FromRow(row)!;
        row.ResolvedM3U8Url = null;
        row.ResolvedUnderVpn = null;
        pool.SwitchToStream(1);

        // Act
        var restored = SwitchBackCommands.RestoreAndSwitchTo(pool, candidate);

        // Assert
        Assert.True(restored);
        Assert.Equal(route, row.ResolvedUnderVpn);
        Assert.Equal(candidate.PlaylistUrl, row.ResolvedM3U8Url);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Rule_SwitchBackAfterAUseVpnChange_ResolvesFresh(bool wantsVpnOnReturn, bool expectFresh)
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var row = Row("channel-north", resolvedUnderVpn: true);
        var leftUrl = row.ResolvedM3U8Url!;
        var pool = Pool(connection, row, Row("channel-south", resolvedUnderVpn: true));
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(2);
        var attaches = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (_, _) => Task.FromResult<string?>(FreshUrl),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });
        var candidate = SwitchBackCommands.FromRow(row)!;
        row.ResolvedM3U8Url = null; // the CDN-unreachable move-on clears it
        pool.SwitchToStream(1);
        connection.WantsVpn = wantsVpnOnReturn;

        // Act
        var restored = SwitchBackCommands.RestoreAndSwitchTo(pool, candidate);
        var switched = await actions.SwitchToCurrentAsync(true, null, run => run());

        // Assert
        Assert.True(restored);
        Assert.True(switched);
        Assert.Equal([expectFresh ? FreshUrl : leftUrl], attaches);
    }

    [Fact]
    public async Task Rule_SwitchBackToALinkFromAnEarlierExit_ResolvesFresh()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var row = Row("channel-north", resolvedUnderVpn: true);
        row.ResolvedUnderExit = 0;
        var pool = Pool(connection, row, Row("channel-south", resolvedUnderVpn: true));
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(2);
        var attaches = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (_, _) => Task.FromResult<string?>(FreshUrl),
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });
        var candidate = SwitchBackCommands.FromRow(row)!;
        row.ResolvedM3U8Url = null;
        row.ResolvedUnderExit = null;
        pool.SwitchToStream(1);
        connection.NoteExitChanged();

        // Act
        SwitchBackCommands.RestoreAndSwitchTo(pool, candidate);
        await actions.SwitchToCurrentAsync(true, null, run => run());

        // Assert
        Assert.Equal(0, row.ResolvedUnderExit);
        Assert.Equal([FreshUrl], attaches);
    }
}
