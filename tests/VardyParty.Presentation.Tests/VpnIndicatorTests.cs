using System;
using System.Linq;
using AutoFixture;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

public class VpnIndicatorTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(VpnConnectionState.Connected, VpnIndicatorKind.Connected)]
    [InlineData(VpnConnectionState.Reconnecting, VpnIndicatorKind.NotConnected)]
    [InlineData(VpnConnectionState.Off, VpnIndicatorKind.Off)]
    public void From_MapsEachCoordinatorStateToItsOwnLook(
        VpnConnectionState state, VpnIndicatorKind expected)
    {
        // Arrange
        // (the state is the only input)

        // Act
        var indicator = VpnIndicator.From(state);

        // Assert
        Assert.Equal(expected, indicator.Kind);
    }

    [Theory]
    [InlineData(VpnConnectionState.Connected, true)]
    [InlineData(VpnConnectionState.Reconnecting, false)]
    [InlineData(VpnConnectionState.Off, false)]
    public void IsConnected_IsTrueOnlyForTheConnectedState(VpnConnectionState state, bool expected)
    {
        // Arrange
        // (the state is the only input)

        // Act
        var connected = VpnIndicator.From(state).IsConnected;

        // Assert
        Assert.Equal(expected, connected);
    }

    [Fact]
    public void From_AnUndefinedState_NeverClaimsAConnection()
    {
        // Arrange
        var undefined = (VpnConnectionState)_fixture.Create<int>();
        Assert.False(Enum.IsDefined(undefined));

        // Act
        var indicator = VpnIndicator.From(undefined);

        // Assert
        Assert.False(indicator.IsConnected);
        Assert.True(indicator.IsNotConnected);
    }

    [Fact]
    public void From_Reconnecting_ReadsAsNotConnected()
    {
        // Arrange
        var state = VpnConnectionState.Reconnecting;

        // Act
        var indicator = VpnIndicator.From(state);

        // Assert
        Assert.True(indicator.IsNotConnected);
        Assert.Contains("not connected", indicator.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Looks_DifferByGlyphAndWording_NotColourAlone()
    {
        // Arrange
        var looks = Enum.GetValues<VpnConnectionState>().Select(VpnIndicator.From).ToList();

        // Act
        var glyphs = looks.Select(l => l.Glyph).Distinct().Count();
        var texts = looks.Select(l => l.Text).Distinct().Count();

        // Assert
        Assert.Equal(looks.Count, glyphs);
        Assert.Equal(looks.Count, texts);
    }
}
