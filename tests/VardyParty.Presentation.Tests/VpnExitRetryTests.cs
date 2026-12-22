using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public sealed class VpnExitRetryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ManualTime _time = new();

    [Fact]
    public void TakeWhenExitConnects_AfterAnExitOfflineRefusal_ReturnsTheGameOnce()
    {
        // Arrange
        var (sut, game) = Armed(Refused(VpnRefusalText.ExitOfflineText));

        // Act
        var first = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);
        var second = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);

        // Assert
        Assert.Same(game, first);
        Assert.Null(second);
    }

    [Theory]
    [InlineData(VpnRefusalText.EgressSameAddressText)]
    [InlineData(VpnRefusalText.NoProfileText)]
    [InlineData(VpnRefusalText.EgressUnverifiedText)]
    public void Arm_ForARefusalOfAnExitThatIsUp_NeverRetries(string refusal)
    {
        // Arrange
        var (sut, _) = Armed(Refused(refusal));

        // Act
        var taken = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);

        // Assert
        Assert.Null(taken);
    }

    [Fact]
    public void Arm_WhileTheChipStillSaysConnected_WaitsForADropFirst()
    {
        // Arrange
        var sut = new VpnExitRetry(_time);
        var game = _fixture.Create<Game>();
        sut.Arm(game, Refused(null), VpnConnectionState.Connected);

        // Act
        var atOnce = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);
        sut.TakeWhenExitConnects(VpnConnectionState.Reconnecting, wantsVpn: true);
        var afterReconnect = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);

        // Assert
        Assert.Null(atOnce);
        Assert.Same(game, afterReconnect);
    }

    [Fact]
    public void TakeWhenExitConnects_AfterTheWindow_IsNothing()
    {
        // Arrange
        var (sut, _) = Armed(Refused(null));
        _time.Now += VpnExitRetry.Window + TimeSpan.FromSeconds(1);

        // Act
        var taken = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);

        // Assert
        Assert.Null(taken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurningUseVpnOff_OrDisarming_DropsTheRetry(bool disarm)
    {
        // Arrange
        var (sut, _) = Armed(Refused(null));
        if (disarm)
            sut.Disarm();
        else
            sut.TakeWhenExitConnects(VpnConnectionState.Off, wantsVpn: false);

        // Act
        var taken = sut.TakeWhenExitConnects(VpnConnectionState.Connected, wantsVpn: true);

        // Assert
        Assert.Null(taken);
    }

    private static StreamResolutionOutcome Refused(string? text) => new() { VpnRefused = true, VpnRefusalText = text };

    private (VpnExitRetry Sut, Game Game) Armed(StreamResolutionOutcome outcome)
    {
        var sut = new VpnExitRetry(_time);
        var game = _fixture.Create<Game>();
        sut.Arm(game, outcome, VpnConnectionState.Reconnecting);
        return (sut, game);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
