using System;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Hosting;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Protocol CLI-SEC-02: the carrier's upgrade request carries the Identity Provider bearer and the
/// exit tunnel token, so it never goes out as clear text across the LAN, pinned or not.
/// </summary>
public sealed class VpnCarrierCleartextTests
{
    private const string Pin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Theory]
    [Trait("Protocol", "CLI-SEC-02")]
    [InlineData("ws://192.168.1.20:5021/vpn/tunnel", null)]
    [InlineData("ws://192.168.1.20:5021/vpn/tunnel", Pin)]
    [InlineData("ws://127.0.0.1:5021/vpn/tunnel", Pin)]
    [InlineData("ws://msi.local:5021/vpn/tunnel", null)]
    public void ACleartextTunnel_ThatWouldCrossTheNetworkOrDowngradeAPinnedService_IsRefused(string uri, string? pin)
    {
        Assert.True(VpnTunnelCarrier.RefusesCleartext(Request(uri, pin)));
    }

    [Theory]
    [Trait("Protocol", "CLI-SEC-02")]
    [InlineData("wss://192.168.1.20:5021/vpn/tunnel", Pin)]
    [InlineData("wss://192.168.1.20:5021/vpn/tunnel", null)]
    [InlineData("ws://127.0.0.1:5021/vpn/tunnel", null)]
    [InlineData("ws://[::1]:5021/vpn/tunnel", null)]
    public void TlsOrAnUnpinnedLoopbackTunnel_IsAllowed(string uri, string? pin)
    {
        Assert.False(VpnTunnelCarrier.RefusesCleartext(Request(uri, pin)));
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-02")]
    public async Task StartAsync_ToAnUnpinnedLanServiceOverWs_ThrowsBeforeSendingAnything()
    {
        // Arrange — 192.0.2.0/24 is TEST-NET: a connect attempt would hang, not fail fast.
        var carrier = new VpnTunnelCarrier();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act / Assert
        await Assert.ThrowsAsync<LocalServiceDowngradeException>(() =>
            carrier.StartAsync(Request("ws://192.0.2.10:5021/vpn/tunnel", null), cts.Token));
        Assert.False(carrier.IsConnected);
    }

    private static VpnCarrierRequest Request(string uri, string? pin) =>
        new(new Uri(uri), "access-token", "conn-1", "192.168.1.108", 48732, "tunnel-token", LocalServicePinSha256: pin);
}
