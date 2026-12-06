using System;
using System.Collections.Generic;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class VpnSelfTestStatusTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Format_WhenOk_NamesEgressViaVpnAndIp()
    {
        // Arrange
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, true)
            .With(r => r.ViaVpn, true)
            .With(r => r.FailedHop, (string?)null)
            .With(r => r.Error, (string?)null)
            .With(r => r.Ip, "203.0.113.50")
            .With(r => r.City, "Testville")
            .With(r => r.Region, "TX")
            .With(r => r.Country, "Testland")
            .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
            [
                new VpnSelfTestHop("vpn.enabled", true, null),
                new VpnSelfTestHop("egress.probe", true, "203.0.113.50")
            ])
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.Contains("egress via VPN is OK", text, StringComparison.Ordinal);
        Assert.Contains("203.0.113.50", text, StringComparison.Ordinal);
        Assert.Contains("Testville", text, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Format_WhenFailed_NamesTheFailedHopAndDetail()
    {
        // Arrange
        var detail = "this client's VPN tunnel websocket is not connected";
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.ViaVpn, false)
            .With(r => r.FailedHop, "tunnel.connected")
            .With(r => r.Error, detail)
            .With(r => r.Ip, (string?)null)
            .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
            [
                new VpnSelfTestHop("vpn.enabled", true, null),
                new VpnSelfTestHop("tunnel.connected", false, detail)
            ])
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.StartsWith("VPN self-test failed at tunnel.connected:", text, StringComparison.Ordinal);
        Assert.Contains("tunnel websocket is not connected", text, StringComparison.Ordinal);
        Assert.DoesNotContain("VPN self-test failed.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_WhenEgressProbeThrottledViaVpn_ReportsOkNotAVpnFault()
    {
        // Arrange — HTTP 429 from a geo IP host through the proxy is not a VPN fault.
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.ViaVpn, true)
            .With(r => r.FailedHop, "egress.probe")
            .With(r => r.Error, "probe returned 429 from ipapi.co")
            .With(r => r.Ip, (string?)null)
            .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)
            [
                new VpnSelfTestHop("proxy.open", true, "http://127.0.0.1:1"),
                new VpnSelfTestHop("egress.probe", false, "probe returned 429 from ipapi.co")
            ])
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert — same OK wording as a real pass; no throttle / geo / 429 noise.
        Assert.Equal("VPN self-test: local-service egress via VPN is OK.", text);
        Assert.DoesNotContain("failed", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("429", text, StringComparison.Ordinal);
        Assert.DoesNotContain("asked too often", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ipapi", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("exit.ready", "exit owner has not marked the tunnel ready", false)]
    [InlineData("egress.probe", "tunnel CONNECT to probe.example failed (proxy 502)", true)]
    [InlineData("vpn.enabled", "vpn is off", false)]
    public void Format_MapsViaVpnFlagIntoStatus(string hop, string detail, bool viaVpn)
    {
        // Arrange
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.ViaVpn, viaVpn)
            .With(r => r.FailedHop, hop)
            .With(r => r.Error, detail)
            .With(r => r.Ip, (string?)null)
            .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)[new VpnSelfTestHop(hop, false, detail)])
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.Contains("failed at " + hop + ":", text, StringComparison.Ordinal);
        Assert.Contains(detail, text, StringComparison.Ordinal);
        if (viaVpn)
        {
            Assert.Contains("proxy was open", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("proxy was open", text, StringComparison.Ordinal);
        }
    }
}
