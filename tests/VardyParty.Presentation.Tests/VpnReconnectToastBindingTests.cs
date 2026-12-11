using System;
using System.Collections.Generic;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// The binding is the one piece of glue the Windows, Android and Linux heads
/// share, so these tests are the behavioural half of the platform-parity proof.
/// </summary>
public class VpnReconnectToastBindingTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly List<string> _calls = new();

    private VpnReconnectToastPolicy CreatePolicy(VpnConnectionState state)
    {
        var vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        return new VpnReconnectToastPolicy(vpn.Object);
    }

    private VpnReconnectToastBinding CreateBinding(
        VpnReconnectToastPolicy policy, PlaybackChromePresenter? chrome = null) =>
        new(
            policy,
            chrome,
            setToastVisible: visible => _calls.Add(visible ? "show" : "hide"),
            cancelMatchToast: () => _calls.Add("cancel-match"),
            runOnUi: action => { _calls.Add("ui"); action(); });

    [Fact]
    public void Shows_AfterCancellingTheMatchToast_WhenReconnectingWhilePlaying()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Connected);
        using var sut = CreateBinding(policy);
        _calls.Clear();

        // Act
        policy.IsPlaybackActive = true;
        policy.SetVpnState(VpnConnectionState.Reconnecting);

        // Assert
        Assert.True(sut.IsShown);
        Assert.Equal(new[] { "ui", "cancel-match", "show" }, _calls);
    }

    [Fact]
    public void Shows_AtOnce_WhenThePlayerOpensWhileAlreadyReconnecting()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Reconnecting);
        policy.IsPlaybackActive = true;

        // Act
        using var sut = CreateBinding(policy);

        // Assert
        Assert.True(sut.IsShown);
        Assert.Contains("show", _calls);
    }

    [Fact]
    public void StaysShown_UntilConnected_ThenHides()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Reconnecting);
        policy.IsPlaybackActive = true;
        using var sut = CreateBinding(policy);
        _calls.Clear();

        // Act
        var stillShown = sut.IsShown;
        policy.SetVpnState(VpnConnectionState.Connected);

        // Assert
        Assert.True(stillShown);
        Assert.False(sut.IsShown);
        Assert.Equal(new[] { "ui", "hide" }, _calls);
    }

    [Fact]
    public void Hides_WhenTheVpnIsTurnedOff()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Reconnecting);
        policy.IsPlaybackActive = true;
        using var sut = CreateBinding(policy);

        // Act
        policy.SetVpnState(VpnConnectionState.Off);

        // Assert
        Assert.False(sut.IsShown);
        Assert.Equal("hide", _calls[^1]);
    }

    [Fact]
    public void Hides_WhenThePlayerCloses()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Reconnecting);
        policy.IsPlaybackActive = true;
        using var sut = CreateBinding(policy);

        // Act
        policy.IsPlaybackActive = false;

        // Assert
        Assert.False(sut.IsShown);
        Assert.Equal("hide", _calls[^1]);
    }

    [Fact]
    public void Show_CancelsAStreamToastOnScreen_AndHideRestoresOneTheStreamStillOwes()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Connected);
        policy.IsPlaybackActive = true;
        var chrome = new PlaybackChromePresenter(toastBlock: policy);
        chrome.ApplyOverlayInfo(_fixture.Build<PlayerOverlayInfo>()
            .With(i => i.Index, 1).With(i => i.Total, 3).With(i => i.Resolution, "1280x720").Create());
        chrome.SetContentState(PlaybackChromeContentState.Switching);
        Assert.True(chrome.IsStreamToastVisible);
        using var sut = CreateBinding(policy, chrome);

        // Act
        policy.SetVpnState(VpnConnectionState.Reconnecting);
        var visibleWhileReconnecting = chrome.IsStreamToastVisible;
        policy.SetVpnState(VpnConnectionState.Connected);

        // Assert
        Assert.False(visibleWhileReconnecting);
        Assert.True(chrome.IsStreamToastVisible);
    }

    [Fact]
    public void Dispose_Unsubscribes_AndLaterChangesDoNothing()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Connected);
        policy.IsPlaybackActive = true;
        var sut = CreateBinding(policy);
        _calls.Clear();

        // Act
        sut.Dispose();
        sut.Dispose();
        policy.SetVpnState(VpnConnectionState.Reconnecting);

        // Assert
        Assert.Empty(_calls);
        Assert.False(sut.IsShown);
    }

    [Fact]
    public void RepeatedReconnectingUpdates_ShowTheToastOnlyOnce()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Connected);
        policy.IsPlaybackActive = true;
        using var sut = CreateBinding(policy);
        _calls.Clear();

        // Act
        policy.SetVpnState(VpnConnectionState.Reconnecting);
        policy.SetVpnState(VpnConnectionState.Reconnecting);

        // Assert
        Assert.Single(_calls, "show");
    }

    [Fact]
    public void Constructor_RejectsMissingCollaborators()
    {
        // Arrange
        using var policy = CreatePolicy(VpnConnectionState.Off);

        // Act
        var noPolicy = Record.Exception(() => new VpnReconnectToastBinding(
            null!, null, _ => { }, () => { }, a => a()));
        var noUi = Record.Exception(() => new VpnReconnectToastBinding(
            policy, null, _ => { }, () => { }, null!));

        // Assert
        Assert.IsType<ArgumentNullException>(noPolicy);
        Assert.IsType<ArgumentNullException>(noUi);
    }
}
