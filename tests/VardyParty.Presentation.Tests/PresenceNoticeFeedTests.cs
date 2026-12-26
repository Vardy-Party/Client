using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class PresenceNoticeFeedTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly VpnReconnectToastPolicy _vpnToast = new() { IsPlaybackActive = true };
    private readonly PresenceNoticeFeed _sut;

    public PresenceNoticeFeedTests()
    {
        _sut = new PresenceNoticeFeed(_vpnToast, _time);
        _sut.SetPlaying(true);
    }

    public void Dispose() => _sut.Dispose();

    [Fact]
    public void Notices_ShowOneAtATime_ForFourSeconds()
    {
        // Arrange
        _sut.Post("Pip joined");
        _sut.Post("Marlowe joined");
        var first = _sut.Current;

        // Act
        _time.Advance(PresenceNoticeFeed.ShowFor);

        // Assert
        Assert.Equal("Pip joined", first);
        Assert.Equal("Marlowe joined", _sut.Current);
    }

    [Fact]
    public void WithNoStreamOnScreen_NothingIsShownOrKept()
    {
        // Arrange
        _sut.SetPlaying(false);

        // Act
        _sut.Post("Pip joined");
        _sut.SetPlaying(true);

        // Assert
        Assert.Null(_sut.Current);
    }

    [Fact]
    public void WhileTheVpnToastIsUp_ANoticeWaits()
    {
        // Arrange
        _sut.Post("Pip joined");

        // Act
        _vpnToast.SetVpnState(VpnConnectionState.Reconnecting);
        var during = _sut.Current;
        _time.Advance(TimeSpan.FromMinutes(1));
        _vpnToast.SetVpnState(VpnConnectionState.Connected);

        // Assert
        Assert.Null(during);
        Assert.Equal("Pip joined", _sut.Current);
    }

    [Fact]
    public void ABinding_DrawsAndThenHides()
    {
        // Arrange
        var drawn = new List<string?>();
        using var binding = new PresenceNoticeBinding(_sut, drawn.Add, action => action());
        _sut.Post("Pip joined");

        // Act
        _time.Advance(PresenceNoticeFeed.ShowFor);

        // Assert
        Assert.Equal([null, "Pip joined", null], drawn);
    }
}
