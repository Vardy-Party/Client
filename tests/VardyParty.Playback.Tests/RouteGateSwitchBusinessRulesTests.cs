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
/// Route gate (docs/STREAM_PLAYBACK_RULES.md, "Playback URL route gate"): a playback URL and
/// its segment tokens can be bound to the exit IP, so a pool row resolved under one VPN route
/// is not attached after the device flipped to the other. The switch resolves fresh while the
/// picture that is playing keeps playing; nothing is marked bad and nothing is replayed.
/// </summary>
public class RouteGateSwitchBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string TokenUrl(string channel) =>
        $"https://edge.northgate.test/main/secure/{new string('a', 64)}/{DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()}/{channel}.m3u8";

    private static EnrichedStream HarvestedChip(string channel, bool? resolvedUnderVpn) => new()
    {
        Stream = new StreamModel { Url = $"https://{channel}.northgate.test/match", Channel = channel },
        Status = StreamResolutionStatus.Healthy,
        ResolvedM3U8Url = TokenUrl(channel),
        RewrittenSegments = ["https://cdn.northgate.test/seg.exe?_s2=1"],
        ResolvedUnderVpn = resolvedUnderVpn,
    };

    private (PlaybackPoolCommandActions Actions, List<string> Attaches, List<string> Resolved) Sut(
        EnrichedStream row,
        LocalServiceConnection? connection,
        string freshUrl)
    {
        var pool = new StreamSwitchingService(logger: null, connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        pool.AddHealthyStream(row);
        var session = new PlaybackSessionController();
        session.SetHealthyStreamCount(1);
        var attaches = new List<string>();
        var resolved = new List<string>();
        var actions = new PlaybackPoolCommandActions(
            session,
            pool,
            (stream, _) =>
            {
                resolved.Add(stream.Stream.Channel!);
                return Task.FromResult<string?>(freshUrl);
            },
            attachViaSession: (url, _, _) => attaches.Add(url),
            applyCommand: _ => { });
        return (actions, attaches, resolved);
    }

    [Fact]
    public async Task Rule_RowResolvedWithVpnOn_IsResolvedFresh_WhenTheVpnIsNowOff()
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = false;
        var row = HarvestedChip("channel-north", resolvedUnderVpn: true);
        var cachedUrl = row.ResolvedM3U8Url!;
        var (actions, attaches, resolved) = Sut(row, connection, "https://edge.northgate.test/direct/fresh.m3u8");

        // Act
        var switched = await actions.SwitchToCurrentAsync(true, null, run => run());

        // Assert
        Assert.True(switched);
        Assert.Equal(["channel-north"], resolved);
        Assert.Equal(["https://edge.northgate.test/direct/fresh.m3u8"], attaches);
        Assert.DoesNotContain(cachedUrl, attaches);
    }

    [Fact]
    public async Task Rule_RowResolvedWithVpnOn_AttachesCached_WhenTheVpnIsStillOn()
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var row = HarvestedChip("channel-north", resolvedUnderVpn: true);
        var cachedUrl = row.ResolvedM3U8Url!;
        var (actions, attaches, resolved) = Sut(row, connection, "https://edge.northgate.test/vpn/fresh.m3u8");

        // Act
        var switched = await actions.SwitchToCurrentAsync(true, null, run => run());

        // Assert
        Assert.True(switched);
        Assert.Empty(resolved);
        Assert.Equal([cachedUrl], attaches);
    }

    [Fact]
    public async Task Rule_HostWithNoRouteSource_AttachesCachedAsBefore()
    {
        // Arrange
        var row = HarvestedChip("channel-north", resolvedUnderVpn: true);
        var cachedUrl = row.ResolvedM3U8Url!;
        var (actions, attaches, resolved) = Sut(row, connection: null, "https://edge.northgate.test/vpn/fresh.m3u8");

        // Act
        var switched = await actions.SwitchToCurrentAsync(true, null, run => run());

        // Assert
        Assert.True(switched);
        Assert.Empty(resolved);
        Assert.Equal([cachedUrl], attaches);
    }

    [Fact]
    public void StreamSwitchingService_ReportsTheConnectionsCurrentRoute()
    {
        // Arrange
        var connection = _fixture.Create<LocalServiceConnection>();
        connection.WantsVpn = true;
        var withRoute = new StreamSwitchingService(logger: null, connection);
        var withoutRoute = new StreamSwitchingService();

        // Act
        var onBefore = withRoute.CurrentWantsVpn;
        connection.WantsVpn = false;
        var offAfter = withRoute.CurrentWantsVpn;

        // Assert
        Assert.True(onBefore);
        Assert.False(offAfter);
        Assert.Null(withoutRoute.CurrentWantsVpn);
    }
}
