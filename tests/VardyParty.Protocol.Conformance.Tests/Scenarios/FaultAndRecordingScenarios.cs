using System.Net;
using System.Text.Json.Nodes;
using VardyParty.Protocol.Conformance.Tests.Harness;

namespace VardyParty.Protocol.Conformance.Tests.Scenarios;

/// <summary>Fault injection and message recording between the binaries.</summary>
[Collection(nameof(BinaryCollection))]
[Trait("Category", "Conformance")]
[Trait("Layer", "binary")]
public sealed class FaultAndRecordingScenarios
{
    private static string? Skip => Net.LanAllowed ? null : Net.LanSkipReason;

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-KEY-05")]
    [Trait("Protocol", "SRV-FC-01")]
    [Trait("Protocol", "CLI-ST-02")]
    [Trait("Protocol", "CLI-ST-05")]
    public Task CarrierFlap_ExitReadyClears_PlayIsRefused_ThenTheOwnerReconnects(string platform)
    {
        return Catalogue.RunAsync("B2B-FLT-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var owner = await VpnScenarios.OwnerAsync(rig, platform);

            // Act
            // Flap the Client-Server leg and keep it down for a few seconds.
            rig.Relay.Fault = RelayFault.Reset;
            rig.Relay.Flap();
            var down = await rig.WaitStatusAsync(s => !Rig.Flag(s, "exitReady"), "exitReady cleared on carrier loss", 5000);
            var duringState = await owner.WaitAsync("connection", "Reconnecting", 15000);
            using (var watcher = rig.Server.PinnedClient(rig.Bearer, "watcher-during-flap"))
            {
                Assert.Equal(503, (await Scripted.SendAsync(watcher, HttpMethod.Get, Scripted.PlayPath())).Status);
            }

            rig.Relay.Fault = RelayFault.None;
            await owner.WaitAsync("connection", "Connected", 60000);
            await rig.WaitStatusAsync(s => Rig.Flag(s, "exitReady"), "exitReady back after reconnect", 60000);
            var after = await owner.StateAsync();

            // Assert
            Assert.False(Rig.Flag(down, "exitReady"));
            Assert.True(duringState["enabled"]!.GetValue<bool>(), "VPN preference changed during the flap");
            Assert.True(after["enabled"]!.GetValue<bool>());
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-01")]
    [Trait("Protocol", "SRV-KEY-05")]
    public Task PartialWritesAndDelay_TheProtocolStillWorks(string platform)
    {
        return Catalogue.RunAsync("B2B-FLT-02", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            rig.Relay.Fault = RelayFault.PartialWrites;
            var owner = await VpnScenarios.OwnerAsync(rig, platform);

            // Act
            Assert.Equal(200, (await owner.RequestAsync("/vpn"))["status"]!.GetValue<int>());

            rig.Relay.Fault = RelayFault.Delay;
            rig.Relay.DelayMs = 800;
            var slow = await owner.RequestAsync("/vpn");

            // Assert
            Assert.Equal(200, slow["status"]!.GetValue<int>());
            Assert.True(Rig.Flag(await rig.StatusAsync(), "exitReady"));
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-SEC-04")]
    [Trait("Protocol", "CLI-ST-03")]
    [Trait("Protocol", "CLI-SEC-01")]
    [Trait("Protocol", "SRV-SEC-03")]
    [Trait("Protocol", "SRV-MSG-02")]
    public Task Recording_OwnerFlowOrderAndHeaders_MatchTheSpec(string platform)
    {
        return Catalogue.RunAsync("B2B-REC-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await using var recorder = new TlsMitmProxy(rig.Server.Host, new IPEndPoint(rig.Server.Host, rig.Server.HttpsPort), rig.Server.CertSha256);
            var owner = await rig.ClientAsync(platform, start: false, viaRelay: false);
            // This Client is deliberately told to trust the recorder (its fingerprint in the reply).
            await owner.AnnounceAsync(rig.Host, LocalServiceProcess.Rewrite(await rig.Server.DiscoveryReplyAsync(), r =>
            {
                r["httpsPort"] = recorder.Port;
                r["certSha256"] = recorder.Sha256;
            }));
            await owner.StartAsync();
            await owner.SupplyAsync(Rig.SampleConf());
            await owner.VpnAsync(true);

            // Act
            await owner.WaitAsync("connection", "Connected");
            await rig.WaitStatusAsync(s => s["exitStage"]?["stage"]?.GetValue<string>() == "connected", "exit stage connected");
            await Task.Delay(500);

            var requests = recorder.Requests.ToList();
            var log = string.Join("\n", requests.Select(r => r + " token=" + (r.Header("X-Vardy-Tunnel-Token") is null ? "-" : "yes")));
            int Index(string method, string path) => requests.FindIndex(r => r.Method == method && r.Path.StartsWith(path, StringComparison.Ordinal));

            // Assert
            Assert.All(requests, r => Assert.False(string.IsNullOrEmpty(r.Header("X-Vardy-Connection")), r + " has no connection id"));
            Assert.All(requests.Where(r => r.Path != "/health"), r => Assert.StartsWith("Bearer ", r.Header("Authorization") ?? ""));
            var enable = Index("POST", "/vpn/enable");
            var carrier = Index("GET", "/vpn/tunnel");
            var ready = Index("POST", "/vpn/ready");
            var stage = Index("POST", "/vpn/stage");
            Assert.True(enable >= 0 && carrier > enable && ready > enable && stage > enable, "order:\n" + log);
            Assert.NotNull(requests[ready].Header("X-Vardy-Tunnel-Token"));
            Assert.All(requests.Where(r => r.Path.StartsWith("/vpn/stage", StringComparison.Ordinal)), r => Assert.NotNull(r.Header("X-Vardy-Tunnel-Token")));
            Assert.Equal("websocket", requests[carrier].Header("Upgrade")?.ToLowerInvariant());

            // The token the Owner holds never shows in the Server's log or on GET /vpn.
            var token = requests[ready].Header("X-Vardy-Tunnel-Token")!;
            Assert.DoesNotContain(token, rig.Server.Log);
            Assert.DoesNotContain(token, (await rig.StatusAsync()).ToJsonString());

            // The carrier opens on the bearer alone; the tunnel token is not needed for it.
            Assert.Equal("open", await Scripted.TryOpenCarrierAsync(rig.Server, rig.Bearer, "bearer-only-carrier"));
            Assert.NotEqual("open", await Scripted.TryOpenCarrierAsync(rig.Server, null, "no-bearer-carrier", token));
        }, Skip);
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-OFF-01")]
    public Task Recording_VpnHeaderFollowsThePreference(string platform)
    {
        return Catalogue.RunAsync("B2B-REC-02", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await using var recorder = new TlsMitmProxy(rig.Server.Host, new IPEndPoint(rig.Server.Host, rig.Server.HttpsPort), rig.Server.CertSha256);
            var client = await rig.ClientAsync(platform, start: false, viaRelay: false);
            await client.AnnounceAsync(rig.Host, LocalServiceProcess.Rewrite(await rig.Server.DiscoveryReplyAsync(), r =>
            {
                r["httpsPort"] = recorder.Port;
                r["certSha256"] = recorder.Sha256;
            }));
            await client.StartAsync();

            // Act
            await client.VpnAsync(false);
            await client.OkAsync(new JsonObject { ["op"] = "play", ["url"] = "http://origin.example.invalid/off" });
            await client.VpnAsync(true);
            await client.OkAsync(new JsonObject { ["op"] = "play", ["url"] = "http://origin.example.invalid/on" });

            var plays = recorder.Requests.Where(r => r.Path.StartsWith("/play", StringComparison.Ordinal)).ToList();
            var off = plays.Where(r => r.Path.Contains("%2Foff", StringComparison.OrdinalIgnoreCase) || r.Path.Contains("/off", StringComparison.Ordinal)).ToList();
            var on = plays.Where(r => r.Path.Contains("%2Fon", StringComparison.OrdinalIgnoreCase) || r.Path.EndsWith("/on", StringComparison.Ordinal)).ToList();

            // Assert
            Assert.NotEmpty(off);
            Assert.NotEmpty(on);
            Assert.All(off, r => Assert.Equal("0", r.Header("X-Vardy-Vpn")));
            Assert.All(on, r => Assert.Null(r.Header("X-Vardy-Vpn")));
        });
    }
}
