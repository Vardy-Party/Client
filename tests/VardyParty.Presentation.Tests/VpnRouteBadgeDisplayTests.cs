using System;
using VardyParty.Kernel;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Protocol CLI-RB-01 / CLI-RB-03 (VAR-6): the route badge and the "VPN made this stream
/// playable" line on the video-info VPN lines show only while VPN is on, only for a stream the
/// judge marked, and never name the VPN provider.
/// </summary>
public class VpnRouteBadgeDisplayTests
{
    [Fact]
    [Trait("Protocol", "CLI-RB-01")]
    public void VideoInfo_ForAMarkedStreamWithVpnOn_SaysVpnMadeThisStreamPlayable_OnTheVpnLines()
    {
        // Arrange
        var model = Model(vpnOn: true, marked: true);

        // Act
        var detail = PlayerChromeText.FormatVideoInfoDetail(model);

        // Assert
        var lines = detail.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var vpn = Array.FindIndex(lines, l => l.StartsWith("VPN: On", StringComparison.Ordinal));
        var made = Array.IndexOf(lines, "VPN made this stream playable");
        Assert.True(vpn >= 0, detail);
        Assert.True(made > vpn, detail);
        Assert.Equal(PlayerChromeText.VpnMadePlayableLine, StreamVpnRouteJudgeText);
    }

    [Theory]
    [Trait("Protocol", "CLI-RB-03")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void VideoInfo_WithoutVpnOrForAnUnmarkedStream_HasNoBadgeAndNoLine(bool vpnOn, bool marked)
    {
        var model = Model(vpnOn, marked);

        Assert.DoesNotContain(PlayerChromeText.VpnMadePlayableLine, PlayerChromeText.FormatVideoInfoDetail(model));
        Assert.Equal("Fubo US", PlayerChromeText.FormatStreamIdentitySuffix(model));
        Assert.DoesNotContain(PlayerChromeText.RouteBadge, PlayerChromeText.FormatStreamIdentityLine(model, "V2"));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-01")]
    public void IdentityRow_ForAMarkedStreamWithVpnOn_CarriesTheRouteBadge_ButNotWhileSwitching()
    {
        var model = Model(vpnOn: true, marked: true);

        Assert.Equal("Fubo US \u00b7 Needs VPN", PlayerChromeText.FormatStreamIdentitySuffix(model));
        Assert.EndsWith("\u00b7 Needs VPN", PlayerChromeText.FormatStreamIdentityLine(model, "V2"));
        Assert.Equal("Fubo US", PlayerChromeText.FormatStreamIdentitySuffix(model, whileSwitching: true));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-03")]
    public void FromPlayback_CopiesTheMark_OnlyWhileTheOverlaySaysVpnIsOn()
    {
        var stream = new EnrichedStream { Stream = new Stream { Url = "https://geo-locked.example/live/1" }, VpnMadePlayable = true };

        var on = PlayerChromeText.FromPlayback(new PlayerOverlayInfo { VpnEnabled = true }, stream, "Playing", null, null, null);
        var off = PlayerChromeText.FromPlayback(new PlayerOverlayInfo { VpnEnabled = false }, stream, "Playing", null, null, null);
        var unknown = PlayerChromeText.FromPlayback(new PlayerOverlayInfo { VpnEnabled = null }, stream, "Playing", null, null, null);

        Assert.True(on.VpnMadePlayable);
        Assert.False(off.VpnMadePlayable);
        Assert.False(unknown.VpnMadePlayable);
    }

    [Fact]
    [Trait("Protocol", "CLI-UI-01")]
    public void TheBadgeAndTheLine_NeverNameTheVpnProvider()
    {
        Assert.DoesNotContain("mullvad", PlayerChromeText.RouteBadge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mullvad", PlayerChromeText.VpnMadePlayableLine, StringComparison.OrdinalIgnoreCase);
    }

    private const string StreamVpnRouteJudgeText = "VPN made this stream playable";

    private static VideoInfoPanelModel Model(bool vpnOn, bool marked) => new()
    {
        PlaybackState = "Playing",
        StreamIndex = 2,
        StreamTotal = 5,
        Channel = "Fubo US",
        VpnEnabled = vpnOn,
        VpnDevice = vpnOn ? "Good Eel" : null,
        VpnMadePlayable = marked,
    };
}
