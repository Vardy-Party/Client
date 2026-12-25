using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VardyParty.Auth;
using VardyParty.Ports;
using VardyParty.Streaming;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.Kernel;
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

    [Theory]
    [InlineData("connection.local-service", "local-service was not found")]
    [InlineData("connection.timeout", "local-service did not respond in time.")]
    [InlineData("connection.http", "local-service self-test request failed")]
    public void Format_WhenNoLocalServiceAnswered_SaysTheResultsAreIncomplete(string hop, string detail)
    {
        // Arrange
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.FailedHop, hop)
            .With(r => r.Error, detail)
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", "192.0.2.10:51820");

        // Assert
        Assert.Equal(VpnSelfTestStatus.Incomplete, text);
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

    [Theory]
    [InlineData("probe returned 429 from the echo host", true)]
    [InlineData("HTTP 429 from the echo host", true)]
    [InlineData("Too Many Requests", true)]
    [InlineData("egress-same-network: exit AS429 is in this host's own country and network", false)]
    [InlineData("egress-unverified: probe returned 429 from the echo host", false)]
    [InlineData("lookup for AS4290 failed", false)]
    [InlineData("no answer from 192.0.2.42:9429", false)]
    public void Format_ReportsOk_OnlyForAThrottledProbe_NotForAny429(string error, bool throttled)
    {
        // Arrange
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.ViaVpn, true)
            .With(r => r.FailedHop, "egress.probe")
            .With(r => r.Error, error)
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.Equal(throttled, text == "VPN self-test: local-service egress via VPN is OK.");
    }

    [Theory]
    [InlineData("egress-same-network: exit AS429 is in this host's own country and network", false)]
    [InlineData("probe returned 429 from the echo host", true)]
    public async Task AReportFromLocalService_IsJudgedByItsStatusNotItsDigits(string error, bool throttled)
    {
        // Arrange — the report as local-service sends it, read by the real HTTP directory.
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            ok = false,
            viaVpn = true,
            failedHop = "egress.probe",
            error,
            hops = new[] { new { id = "egress.probe", ok = false, detail = error } },
        });
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(l => l.GetServiceBaseUrlAsync(It.IsAny<CancellationToken>())).ReturnsAsync("https://192.0.2.10:8756");
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient(new Reply(json)));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync("access-token");
        var directory = new VpnHttpDirectory(factory.Object, lan.Object, tokens.Object, _fixture.Create<LocalServiceConnection>());

        // Act
        var text = VpnSelfTestStatus.Format(await directory.RunSelfTestAsync(CancellationToken.None));

        // Assert
        Assert.Equal(throttled, text == "VPN self-test: local-service egress via VPN is OK.");
    }

    private sealed class Reply(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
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

    // ---------- Client#261: name the profile, own text for the egress guard's refusals ----------

    private VpnSelfTestReport Failed(string hop, string error, bool viaVpn = true) =>
        _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, false)
            .With(r => r.ViaVpn, viaVpn)
            .With(r => r.FailedHop, hop)
            .With(r => r.Error, error)
            .With(r => r.Ip, (string?)null)
            .With(r => r.Hops, (IReadOnlyList<VpnSelfTestHop>)[new VpnSelfTestHop(hop, false, error)])
            .Create();

    [Fact]
    public void Format_WithAProfileName_NamesItFirstWithItsEndpoint()
    {
        // Arrange
        var report = Failed("tunnel.connected", "this client's VPN tunnel websocket is not connected", viaVpn: false);

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", "192.0.2.10:51820");

        // Assert
        Assert.StartsWith("VPN self-test for First Possum (192.0.2.10:51820) failed at tunnel.connected:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_OkWithAProfileName_NamesItFirst()
    {
        // Arrange
        var report = _fixture.Build<VpnSelfTestReport>()
            .With(r => r.Ok, true)
            .With(r => r.ViaVpn, true)
            .With(r => r.Ip, "203.0.113.50")
            .With(r => r.City, "Testville")
            .With(r => r.Region, (string?)null)
            .With(r => r.Country, (string?)null)
            .Create();

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", null);

        // Assert
        Assert.Equal("VPN self-test for First Possum: local-service egress via VPN is OK (203.0.113.50, Testville).", text);
    }

    [Fact]
    public void Format_WithNoProfileKnown_KeepsTheUnnamedWording()
    {
        // Arrange
        var report = Failed("exit.ready", "exit owner has not marked the tunnel ready", viaVpn: false);

        // Act
        var text = VpnSelfTestStatus.Format(report, null, null);

        // Assert
        Assert.Equal("VPN self-test failed at exit.ready: exit owner has not marked the tunnel ready", text);
    }

    [Fact]
    public void Format_NeverPrintsTheProviderNameFromAProfileName()
    {
        // Arrange
        var report = Failed("exit.ready", "not ready", viaVpn: false);

        // Act
        var text = VpnSelfTestStatus.Format(report, "Mullvad Test Eel", null);

        // Assert
        Assert.DoesNotContain("mullvad", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VPN Test Eel", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("egress-unverified: no IP echo came back through the VPN proxy: timeout", VpnRefusalText.EgressUnverifiedText)]
    [InlineData("egress-baseline-unavailable: this host's direct egress is unknown", VpnRefusalText.EgressBaselineUnavailableText)]
    [InlineData("egress-network-unknown: this host's own ASN is unknown", VpnRefusalText.EgressNetworkUnknownText)]
    [InlineData("egress-exit-network-unknown: no network (ASN) is known", VpnRefusalText.EgressExitNetworkUnknownText)]
    [InlineData("egress-provider-unavailable: the provider exit assertion did not succeed (timeout)", VpnRefusalText.EgressProviderUnavailableText)]
    [InlineData("egress IP through the VPN equals this host's direct IP 192.0.2.9", VpnRefusalText.EgressSameAddressText)]
    [InlineData("egress through the VPN is in this host's own country and network (Testland, AS64500)", VpnRefusalText.EgressSameNetworkText)]
    public void Format_EveryEgressGuardRefusal_SaysWhatItMeansAndKeepsTheRawCodeOutOfTheLine(string detail, string expected)
    {
        // Arrange
        var report = Failed("egress.probe", detail);

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", null);

        // Assert
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("egress-", text, StringComparison.Ordinal);
        Assert.StartsWith("VPN self-test for First Possum failed at egress.probe:", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("egress-same-address: reworded refusal about 192.0.2.9", VpnRefusalText.EgressSameAddressText)]
    [InlineData("egress-same-network: reworded refusal", VpnRefusalText.EgressSameNetworkText)]
    [InlineData("egress-not-a-provider-exit: reworded refusal about 192.0.2.9", VpnRefusalText.EgressNotAnExitText)]
    public void Format_ACodePrefixedRefusal_UsesTheCodeAndShowsNeitherCodeNorAddress(string detail, string expected)
    {
        // Arrange
        var report = Failed("egress.probe", detail);

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", null);

        // Assert
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("egress-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.9", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_AnEgressDetailTheGuardDoesNotWrite_IsShownAsItIs()
    {
        // Arrange
        var report = Failed("egress.probe", "connection reset by peer");

        // Act
        var text = VpnSelfTestStatus.Format(report);

        // Assert
        Assert.Equal("VPN self-test failed at egress.probe: connection reset by peer (proxy was open)", text);
    }

    [Fact]
    public void Format_TheProvidersNotAnExitRefusal_UsesItsOwnTextAndNeverShowsTheAddress()
    {
        // Arrange
        var report = Failed("egress.probe", "egress IP 192.0.2.5 is not leaving through the VPN exit");

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", null);

        // Assert
        Assert.Contains(VardyParty.Kernel.VpnRefusalText.EgressNotAnExitText, text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.5", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_AnUnrecognisedEgressDetailCarryingAnAddress_RedactsTheAddress()
    {
        // Arrange
        var report = Failed("egress.probe", "odd failure from 198.51.100.7, 2001:db8::1 and ::ffff:192.0.2.1");

        // Act
        var text = VpnSelfTestStatus.Format(report, "First Possum", null);

        // Assert
        Assert.DoesNotContain("198.51.100.7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("2001:db8", text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ffff", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_AProviderNameInTheEndpointHost_IsScrubbedLikeTheName()
    {
        // Arrange
        var report = Failed("exit.ready", "x", viaVpn: false);

        // Act
        var text = VpnSelfTestStatus.Format(report, "Possum", "relay.mullvad.net:51820");

        // Assert
        Assert.DoesNotContain("mullvad", text, StringComparison.OrdinalIgnoreCase);
    }
}
