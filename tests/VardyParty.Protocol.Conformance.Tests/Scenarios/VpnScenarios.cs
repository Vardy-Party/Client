using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using VardyParty.Protocol.Conformance.Tests.Harness;

namespace VardyParty.Protocol.Conformance.Tests.Scenarios;

/// <summary>Claim, exit, play gating, lifecycle and grace, binary to binary.</summary>
[Collection(nameof(BinaryCollection))]
[Trait("Category", "Conformance")]
[Trait("Layer", "binary")]
public sealed class VpnScenarios
{
    private static readonly string[] InOrder = ["config", "tunnel-up", "handshake-initiated", "handshake-complete", "verifying-traffic", "connected"];

    private static string? Skip => Net.LanAllowed ? null : Net.LanSkipReason;

    internal static async Task<ClientParty> OwnerAsync(Rig rig, string platform, bool viaRelay = true)
    {
        var owner = await rig.ClientAsync(platform, viaRelay);
        await owner.SupplyAsync(Rig.SampleConf());
        await owner.VpnAsync(true);
        await owner.WaitAsync("connection", "Connected");
        await rig.WaitStatusAsync(s => Rig.Flag(s, "exitReady"), "exitReady after the owner came up");
        return owner;
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-04")]
    [Trait("Protocol", "CLI-ST-01")]
    [Trait("Protocol", "CLI-ST-02")]
    [Trait("Protocol", "CLI-ST-03")]
    [Trait("Protocol", "CLI-KEY-01")]
    [Trait("Protocol", "SRV-KEY-05")]
    [Trait("Protocol", "SRV-KEY-06")]
    [Trait("Protocol", "SRV-SEC-03")]
    [Trait("Protocol", "SRV-MSG-03")]
    public Task Owner_ComesUpThroughEveryStage_IsReady_AndNoSecretLeaks(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var conf = Rig.SampleConf();
            var owner = await rig.ClientAsync(platform);
            await owner.OkAsync(new JsonObject { ["op"] = "chipReset" });

            // Act
            await owner.SupplyAsync(conf);
            await owner.VpnAsync(true);
            var state = await owner.WaitAsync("connection", "Connected");
            var status = await rig.WaitStatusAsync(s => s["exitStage"]?["stage"]?.GetValue<string>() == "connected", "exit stage connected");
            for (var i = 0; i < 100 && state["chip"]!.AsArray().LastOrDefault()?.GetValue<string>().StartsWith("connected@", StringComparison.Ordinal) != true; i++)
            {
                await Task.Delay(100);
                state = await owner.StateAsync();
            }

            // Stages reached in order. The minimum on-screen dwell is a presentation rule
            // (VpnStageDisplay, CLI-ST-01) and is covered by VpnStageDisplayTests, not here.
            var chip = state["chip"]!.AsArray().Select(c => c!.GetValue<string>().Split('@')).Select(p => (Stage: p[0], At: long.Parse(p[1]))).ToList();
            var shown = chip.Select(c => c.Stage).Where(s => s != "off").ToList();

            // Assert
            Assert.True(InOrder.SequenceEqual(shown), "chip stages: " + string.Join(",", shown));

            Assert.True(Rig.Flag(status, "enabled") && Rig.Flag(status, "exitReady"));
            Assert.Null(status["tunnelToken"]?.GetValue<string>());
            Assert.DoesNotContain(Rig.PrivateKeyOf(conf), status.ToJsonString());
            Assert.Matches("^[0-9a-f]{64}$", status["exitCertSha256"]!.GetValue<string>());
            var focusKeyed = Catalogue.FocusKeyedPlatforms.Contains(platform);
            Assert.Equal(focusKeyed, status["ownerKeepsKey"]!.GetValue<bool>());
            Assert.False(rig.Relay.SawCleartext(Rig.PrivateKeyOf(conf)), "the private key crossed in cleartext");
            Assert.False(rig.Relay.SawCleartext(rig.Bearer), "the bearer crossed in cleartext");
            Assert.DoesNotContain(Rig.PrivateKeyOf(conf), owner.Log);
            Assert.DoesNotContain(Rig.PrivateKeyOf(conf), rig.Server.Log);
            Assert.DoesNotContain(rig.Bearer, rig.Server.Log);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-FC-02")]
    [Trait("Protocol", "SRV-EG-01")]
    [Trait("Protocol", "SRV-SEC-05")]
    public Task OwnerPlay_GoesThroughTheExit_AndTheEgressIsProven(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-02", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, platform);

            // Act
            var play = await owner.RequestAsync(Scripted.PlayPath());
            var status = await rig.StatusAsync();

            // Assert
            // Past the VPN gate and the egress proof: this conformance host has no scrape plugin.
            Assert.True(play["status"]?.GetValue<int>() == 500 && play["body"]!.GetValue<string>().Contains("plugin not registered", StringComparison.Ordinal),
                "play: " + play.ToJsonString() + "\n" + rig.Diagnostics());
            Assert.True(status["egress"]?["verified"]?.GetValue<bool>() == true, "egress: " + status["egress"]?.ToJsonString());
            Assert.Equal(IpEcho.ExitIp, status["egress"]!["ip"]!.GetValue<string>());
            Assert.True(rig.ExitEcho.Requests > 0);
            Assert.Contains($"localhost:{rig.HostEcho.Port}", (await owner.StateAsync())["exitOpens"]!.AsArray().Select(o => o!.GetValue<string>()));
        }, Skip);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public Task LeakingExit_PlayFailsClosed()
    {
        return Catalogue.RunAsync("B2B-VPN-03", "android-tv", async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await rig.ClientAsync("android-tv");
            await owner.ExitRulesAsync(rig.LeakingEcho, rig.OriginThroughExit);
            await owner.SupplyAsync(Rig.SampleConf());
            await owner.VpnAsync(true);
            await owner.WaitAsync("connection", "Connected");
            await rig.WaitStatusAsync(s => Rig.Flag(s, "exitReady"), "exitReady");

            // Act
            var play = await owner.RequestAsync(Scripted.PlayPath());
            var status = await rig.StatusAsync();

            // Assert
            Assert.Equal(503, play["status"]?.GetValue<int>());
            Assert.NotEqual(true, status["egress"]?["verified"]?.GetValue<bool>());
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-FC-01")]
    [Trait("Protocol", "CLI-FC-01")]
    [Trait("Protocol", "CLI-ST-02")]
    public Task VpnWanted_ClaimNotLive_FailsClosed(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-04", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await Scripted.ParkClaimAsync(rig);
            var client = await rig.ClientAsync(platform);
            await client.VpnAsync(true);
            await Task.Delay(1500);

            // Act
            var play = await client.RequestAsync(Scripted.PlayPath());
            // A remote address (documentation range): the fail-closed dialer refuses at once;
            // a direct attempt would instead hang until the probe timeout.
            var started = DateTime.UtcNow;
            var fetched = await client.FetchAsync("http://203.0.113.77:8080/json");
            var took = DateTime.UtcNow - started;
            var state = await client.StateAsync();

            // Assert
            Assert.True(play["status"]?.GetValue<int>() == 503, "play: " + play.ToJsonString());
            Assert.NotEqual(true, fetched["ok"]?.GetValue<bool>());
            Assert.True(took < TimeSpan.FromSeconds(5), $"the VPN-wanted fetch was not refused at once ({took.TotalSeconds:F1}s): {fetched.ToJsonString()}");
            Assert.NotEqual("Connected", state["connection"]!.GetValue<string>());
            Assert.Equal(0, rig.HostEcho.Requests);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-OFF-01")]
    public Task VpnOff_IsServedDirect_WhileAnotherClaimIsNotLive(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-05", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await Scripted.ParkClaimAsync(rig);
            var client = await rig.ClientAsync(platform);
            await client.VpnAsync(false);

            // Act
            var play = await client.RequestAsync(Scripted.PlayPath());

            // Assert
            Assert.True(play["status"]?.GetValue<int>() == 500 && play["body"]!.GetValue<string>().Contains("plugin not registered", StringComparison.Ordinal),
                "VPN-off play was not served directly: " + play.ToJsonString());
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-KEY-02")]
    [Trait("Protocol", "SRV-KEY-07")]
    [Trait("Protocol", "SRV-KEY-01")]
    [Trait("Protocol", "SRV-MSG-05")]
    [Trait("Protocol", "CLI-SEC-03")]
    [Trait("Protocol", "CLI-ST-03")]
    [Trait("Protocol", "CLI-FC-01")]
    public Task Watcher_StandsDown_IsGatedUntilItsCarrierIsUp_ThenPlaysThroughTheExit(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-06", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, "android-tv");
            var ownerListen = (await rig.StatusAsync())["listenPort"]!.GetValue<int>();

            // A watcher with no carrier yet is gated.
            using (var noCarrier = rig.Server.PinnedClient(rig.Bearer, "watcher-without-carrier"))
            {
                Assert.Equal(503, (await Scripted.SendAsync(noCarrier, HttpMethod.Get, Scripted.PlayPath())).Status);
            }

            var watcher = await rig.ClientAsync(platform);
            await watcher.SupplyAsync(Rig.SampleConf());
            await watcher.VpnAsync(true);
            await watcher.WaitAsync("exitDevice", "Exit Device");

            // VPN is wanted, so from here on the watcher's dialer is the Owner's Exit and never
            // direct (an earlier build cleared it while re-adopting the same Exit and fell back
            // to direct DNS and dials).
            var routed = await watcher.StateAsync();
            Assert.True(routed["transportActive"]?.GetValue<bool>() == true, "watcher route: " + routed.ToJsonString());
            Assert.Equal("RemoteExitProxyDialer", routed["route"]?.GetValue<string>());

            // The watcher's own media route: through the owner's Exit (TLS, pinned, bearer per dial).
            var fetched = await watcher.FetchAsync(Rig.RemoteEcho);
            Assert.True(fetched["ok"]?.GetValue<bool>() == true && fetched["body"]!.GetValue<string>().Contains(IpEcho.ExitIp, StringComparison.Ordinal),
                "watcher fetch: " + fetched.ToJsonString() + "\n" + rig.Diagnostics());
            var state = await watcher.WaitAsync("connection", "Connected");
            var play = await watcher.RequestAsync(Scripted.PlayPath());
            var status = await rig.StatusAsync();

            // Connected: the Exit device is still named on the status line (CLI-ST-03).
            Assert.Contains("Exit Device", state["status"]?.GetValue<string>() ?? "", StringComparison.Ordinal);
            Assert.Equal(ownerListen, status["listenPort"]!.GetValue<int>());
            Assert.True(play["status"]?.GetValue<int>() == 500, "watcher play: " + play.ToJsonString() + "\n" + rig.Diagnostics());

            // One carrier per connection: a second socket for the watcher's connection is refused.
            var second = await Scripted.TryOpenCarrierAsync(rig.Server, rig.Bearer, state["connectionId"]!.GetValue<string>());
            Assert.NotEqual("open", second);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-OFF-02")]
    [Trait("Protocol", "SRV-KEY-02")]
    [Trait("Protocol", "SRV-KEY-06")]
    public Task Owner_TurningVpnOff_ReleasesWithItsToken(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-07", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, platform);

            // Act
            await owner.VpnAsync(false);
            var status = await rig.WaitStatusAsync(s => !Rig.Flag(s, "enabled"), "claim released");

            // Assert
            Assert.False(Rig.Flag(status, "exitReady"));
            Assert.Null(status["exitStage"]?["stage"]?.GetValue<string>());
            Assert.True(Rig.Flag(status, "hasProfile"));
            await owner.WaitAsync("tunnelRunning", false, 10000);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.FocusKeyed), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-KEY-01")]
    [Trait("Protocol", "SRV-KEY-03")]
    [Trait("Protocol", "CLI-KEY-02")]
    public Task TwoFocusedKeyHolders_TheFirstKeepsTheKey(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-08", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var first = await OwnerAsync(rig, platform);
            var before = await rig.StatusAsync();
            Assert.True(before["ownerKeepsKey"]!.GetValue<bool>());

            var second = await rig.ClientAsync(platform == "android" ? "android-tv" : "android");
            await second.SupplyAsync(Rig.SampleConf());
            await second.VpnAsync(true);
            await Task.Delay(3000);
            using var scripted = rig.Server.PinnedClient(rig.Bearer, "scripted-taker");

            // Act
            var takeover = await Scripted.SendAsync(scripted, HttpMethod.Post, "/vpn/enable",
                new { listenHost = Scripted.ParkedListenHost, listenPort = 48733, takeover = true });
            var after = await rig.StatusAsync();

            // Assert
            Assert.Equal(before["listenPort"]!.GetValue<int>(), after["listenPort"]!.GetValue<int>());
            Assert.True(Rig.Flag(after, "exitReady"));
            Assert.Equal("Connected", (await first.StateAsync())["connection"]!.GetValue<string>());
            Assert.True(takeover.Status == 409, "takeover of a live focused key holder answered " + takeover.Status);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-LIFE-01")]
    [Trait("Protocol", "CLI-LIFE-02")]
    public Task BackgroundAndResume_FocusKeyedReleaseAndReclaim_DesktopKeeps(string platform)
    {
        return Catalogue.RunAsync("B2B-VPN-09", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, platform);
            var focusKeyed = Catalogue.FocusKeyedPlatforms.Contains(platform);

            // Act
            await owner.ForegroundAsync(false);
            if (focusKeyed)
            {
                await owner.WaitAsync("tunnelRunning", false, 10000);
                await rig.WaitStatusAsync(s => !Rig.Flag(s, "enabled"), "claim released on background", 10000);
                Assert.True((await owner.StateAsync())["enabled"]!.GetValue<bool>());

                await owner.ForegroundAsync(true);
                try
                {
                    await owner.WaitAsync("connection", "Connected");
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException(e.Message + "\n" + rig.Diagnostics());
                }

                var back = await rig.WaitStatusAsync(s => Rig.Flag(s, "exitReady"), "re-claimed on resume");

                // Assert
                Assert.True((await owner.StateAsync())["tunnelStarts"]!.GetValue<int>() >= 2);
                Assert.True(back["ownerKeepsKey"]!.GetValue<bool>());
            }
            else
            {
                await Task.Delay(2000);
                var status = await rig.StatusAsync();

                // Assert
                Assert.True(Rig.Flag(status, "exitReady"), "a desktop Client released on a focus change it does not report");
                Assert.True((await owner.StateAsync())["tunnelRunning"]!.GetValue<bool>());
            }
        }, Skip);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    [Trait("Protocol", "SRV-KEY-05")]
    public Task OwnerLost_IsReleasedAfterTheGrace_AndTheProfileKept()
    {
        return Catalogue.RunAsync("B2B-VPN-10", "android-tv", async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, "android-tv");

            // Act
            await owner.KillAsync();
            await rig.WaitStatusAsync(s => !Rig.Flag(s, "exitReady"), "exitReady cleared when the carrier closed", 5000);
            var heldAt = DateTime.UtcNow;
            var released = await rig.WaitStatusAsync(s => !Rig.Flag(s, "enabled"), "released after the grace", 50000);
            var after = DateTime.UtcNow - heldAt;

            // Assert
            Assert.True(after >= TimeSpan.FromSeconds(25), $"released after only {after.TotalSeconds:F0}s");
            Assert.Equal("owner-gone", released["releaseReason"]?.GetValue<string>());
            Assert.True(Rig.Flag(released, "hasProfile"));
        }, Skip);
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-04")]
    public Task OwnerLost_ATakeoverIsAllowedOnceItsCarrierIsGone()
    {
        return Catalogue.RunAsync("B2B-VPN-12", "android-tv", async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await OwnerAsync(rig, "android-tv");
            using var scripted = rig.Server.PinnedClient(rig.Bearer, "scripted-taker");

            // Act
            var whileLive = await Scripted.SendAsync(scripted, HttpMethod.Post, "/vpn/enable",
                new { listenHost = Scripted.ParkedListenHost, listenPort = 48734, takeover = true });
            Assert.Equal(409, whileLive.Status);

            await owner.KillAsync();
            await rig.WaitStatusAsync(s => !Rig.Flag(s, "exitReady"), "carrier gone", 5000);
            var afterGone = await Scripted.SendAsync(scripted, HttpMethod.Post, "/vpn/enable",
                new { listenHost = Scripted.ParkedListenHost, listenPort = 48734, takeover = true });

            // Assert
            Assert.True(afterGone.Status == 200, "takeover after the holder's carrier closed answered " + afterGone.Status + " " + afterGone.Body);
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-03")]
    public Task OwnersExit_RefusesCleartextAndUnauthorisedConnect(string platform)
    {
        return Catalogue.RunAsync("B2B-EXIT-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await OwnerAsync(rig, platform);
            var status = await rig.StatusAsync();
            var host = IPAddress.Parse(status["listenHost"]!.GetValue<string>());
            var port = status["listenPort"]!.GetValue<int>();

            // Act
            var plain = await Scripted.RawHttpAsync(host, port, $"CONNECT 127.0.0.1:{rig.ExitEcho.Port} HTTP/1.1\r\nHost: x\r\n\r\n");

            // Assert
            Assert.False(plain.Text.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), "the Exit answered cleartext CONNECT: " + plain.Text);

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port);
            await using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync("exit");
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{rig.ExitEcho.Port} HTTP/1.1\r\nHost: x\r\n\r\n"));
            var buffer = new byte[512];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var n = 0;
            try
            {
                n = await tls.ReadAsync(buffer, cts.Token);
            }
            catch (Exception)
            {
            }

            var answer = Encoding.ASCII.GetString(buffer, 0, n);

            // Assert
            Assert.False(answer.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), "the Exit opened a tunnel without a bearer: " + answer);
            Assert.Equal(0, rig.ExitEcho.Requests);
        }, Skip);
    }
}
