using System.Net;
using System.Text.Json.Nodes;
using VardyParty.Protocol.Conformance.Tests.Harness;

namespace VardyParty.Protocol.Conformance.Tests.Scenarios;

/// <summary>Discovery, pinning, bearer and transport security, binary to binary.</summary>
[Collection(nameof(BinaryCollection))]
[Trait("Category", "Conformance")]
[Trait("Layer", "binary")]
public sealed class SecurityScenarios
{
    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-01")]
    [Trait("Protocol", "SRV-SEC-01")]
    public Task Discovery_LeadsToPinnedHttps_AndNoSecretCrossesInCleartext(string platform)
    {
        return Catalogue.RunAsync("B2B-DISC-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var client = await rig.ClientAsync(platform);

            // Act
            var found = await client.DiscoverAsync();
            var vpn = await client.RequestAsync("/vpn");

            // Assert
            Assert.Equal($"https://{rig.Host}:{rig.Relay.Port}", found["url"]!.GetValue<string>());
            Assert.Equal(rig.Server.CertSha256, found["pinned"]!.GetValue<string>(), ignoreCase: true);
            Assert.Equal(200, vpn["status"]!.GetValue<int>());
            Assert.True(rig.Relay.BytesSeen > 0, "the Client's traffic did not cross the observer");
            Assert.False(rig.Relay.SawCleartext(rig.Bearer), "the bearer crossed the network in cleartext");
            Assert.False(rig.Relay.SawCleartextFragment(rig.Bearer.Split('.')[2]), "part of the bearer crossed in cleartext");
        });
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "SRV-SEC-01")]
    public Task Bearer_EveryInvalidBearerIsRefused_AndNoExitDetailLeaks(string platform)
    {
        return Catalogue.RunAsync("B2B-SEC-01", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await Scripted.ParkClaimAsync(rig);
            var client = await rig.ClientAsync(platform, start: false);
            var cases = new (string Name, string? Bearer, int Expected)[]
            {
                ("expired", rig.Idp.Mint(lifetime: TimeSpan.FromMinutes(-5)), 401),
                ("foreign signing key", rig.Idp.Mint(foreignKey: true), 401),
                ("wrong audience", rig.Idp.Mint(audience: "https://other.example.invalid"), 401),
                ("wrong issuer", rig.Idp.Mint(issuer: "https://other-idp.example.invalid/"), 401),
                ("no stream-viewer role", rig.Idp.Mint(roles: ["guest"]), 403),
                ("valid", rig.Idp.Mint(), 200),
            };

            // Act
            foreach (var (name, bearer, expected) in cases)
            {
                await client.TokenAsync(bearer);
                var reply = await client.RequestAsync("/vpn");

                // Assert
                Assert.True(expected == reply["status"]?.GetValue<int>(), $"{name}: expected {expected}, got {reply.ToJsonString()}");
                if (expected != 200)
                {
                    var body = reply["body"]!.GetValue<string>();
                    Assert.DoesNotContain(Scripted.ParkedListenHost, body);
                    Assert.DoesNotContain("Exit Device", body);
                }
            }

            // No bearer at all, straight to the Server: every guarded route is refused.
            using var anonymous = rig.Server.PinnedClient(bearer: null);
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                     {
                         (HttpMethod.Get, "/vpn", null),
                         (HttpMethod.Get, "/vpn/profile", null),
                         (HttpMethod.Get, Scripted.PlayPath(), null),
                         (HttpMethod.Post, "/mp", new { pageUrl = "http://origin.example.invalid/live" }),
                     })
            {
                var r = await Scripted.SendAsync(anonymous, method, path, body);

                Assert.True(r.Status == 401, $"{path} without a bearer answered {r.Status}");
                Assert.DoesNotContain(Scripted.ParkedListenHost, r.Body);
            }
        });
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-01")]
    public Task Downgrade_AReplyStrippedOfHttpsIsIgnored_AndNothingIsSentInCleartext(string platform)
    {
        return Catalogue.RunAsync("B2B-SEC-02", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await using var cleartext = new TcpRelay(rig.Server.Host, new IPEndPoint(rig.Server.Host, rig.Server.HttpPort));
            var client = await rig.ClientAsync(platform, start: false);
            var reply = LocalServiceProcess.Rewrite(await rig.Server.DiscoveryReplyAsync(), r =>
            {
                r["httpPort"] = cleartext.Port;
                r.Remove("httpsPort");
                r.Remove("certSha256");
            });

            // Act
            await client.AnnounceAsync(rig.Host, reply);
            var found = await client.DiscoverAsync();
            var vpn = await client.RequestAsync("/vpn");

            // Assert
            Assert.Null(found["url"]?.GetValue<string>());
            Assert.NotEqual(true, vpn["ok"]?.GetValue<bool>());
            Assert.Equal(0, cleartext.Connections);
        });
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-01")]
    public Task Mitm_AfterPinning_IsRefused_AndReceivesNoRequest(string platform)
    {
        return Catalogue.RunAsync("B2B-SEC-03", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var client = await rig.ClientAsync(platform, start: false);
            Assert.Equal(200, (await client.RequestAsync("/vpn"))["status"]!.GetValue<int>());
            await using var mitm = new TlsMitmProxy(rig.Server.Host, new IPEndPoint(rig.Server.Host, rig.Server.HttpsPort), rig.Server.CertSha256);
            var original = await rig.Server.DiscoveryReplyAsync();

            // Act
            // The attacker answers discovery with its own port, first with the genuine fingerprint, then with its own.
            foreach (var sha in new[] { rig.Server.CertSha256, mitm.Sha256 })
            {
                await client.AnnounceAsync(rig.Host, LocalServiceProcess.Rewrite(original, r =>
                {
                    r["httpsPort"] = mitm.Port;
                    r["certSha256"] = sha;
                }));
                var vpn = await client.RequestAsync("/vpn");

                // Assert
                Assert.False(vpn["ok"]?.GetValue<bool>() == true && vpn["url"]?.GetValue<string>()?.EndsWith(":" + mitm.Port, StringComparison.Ordinal) == true,
                    "the Client talked to the MITM: " + vpn.ToJsonString());
            }

            // Assert
            Assert.Empty(mitm.Requests);
            Assert.Equal(rig.Server.CertSha256, (await client.StateAsync())["pinned"]!.GetValue<string>(), ignoreCase: true);
        });
    }

    [Theory]
    [MemberData(nameof(Catalogue.AllClients), MemberType = typeof(Catalogue))]
    [Trait("Protocol", "CLI-SEC-01")]
    public Task Mitm_OnFirstContactWithTheGenuineFingerprint_IsRefused(string platform)
    {
        return Catalogue.RunAsync("B2B-SEC-04", platform, async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            await using var mitm = new TlsMitmProxy(rig.Server.Host, new IPEndPoint(rig.Server.Host, rig.Server.HttpsPort), rig.Server.CertSha256);
            var client = await rig.ClientAsync(platform, start: false, viaRelay: false);
            await client.AnnounceAsync(rig.Host, LocalServiceProcess.Rewrite(await rig.Server.DiscoveryReplyAsync(), r => r["httpsPort"] = mitm.Port));

            // Act
            var found = await client.DiscoverAsync();
            var vpn = await client.RequestAsync("/vpn");

            // Assert
            Assert.Null(found["url"]?.GetValue<string>());
            Assert.NotEqual(true, vpn["ok"]?.GetValue<bool>());
            Assert.Empty(mitm.Requests);
            Assert.Null((await client.StateAsync())["pinned"]?.GetValue<string>());
        });
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-02")]
    public Task CleartextListener_SecretRoutesFromALanPeer_Answer426_LoopbackIsServed()
    {
        return Catalogue.RunAsync("B2B-SEC-05", "server", async () =>
        {
            // Arrange
            await using var rig = await Rig.StartAsync();
            var lan = rig.Server.Host;
            Assert.False(IPAddress.IsLoopback(lan), "rig is not on a LAN address");
            var secret = new (string Method, string Path, string Body)[]
            {
                ("GET", "/vpn/profile", ""),
                ("PUT", "/vpn/profile", "{\"conf\":\"x\"}"),
                ("POST", "/vpn/enable", "{}"),
                ("POST", "/vpn/ready", "{}"),
                ("POST", "/vpn/stage", "{}"),
                ("POST", "/vpn/disable", "{}"),
                ("GET", "/vpn/tunnel", ""),
            };

            // Act
            foreach (var (method, path, body) in secret)
            {
                var fromLan = await Scripted.RawHttpAsync(lan, rig.Server.HttpPort, Scripted.Request(method, path, lan.ToString(), rig.Bearer, body), from: lan);
                var fromLoopback = await Scripted.RawHttpAsync(IPAddress.Loopback, rig.Server.HttpPort, Scripted.Request(method, path, "127.0.0.1", rig.Bearer, body));

                // Assert
                Assert.True(fromLan.Status == 426, $"{method} {path} over cleartext from a LAN peer answered {fromLan.Status}");
                Assert.True(fromLoopback.Status is not 426 and not 0, $"{method} {path} over loopback answered {fromLoopback.Status}");
            }

            // Non-secret routes MAY stay on the deprecated listener.
            var health = await Scripted.RawHttpAsync(lan, rig.Server.HttpPort, Scripted.Request("GET", "/health", lan.ToString(), null), from: lan);
            Assert.Equal(200, health.Status);
        }, skip: Net.LanAllowed ? null : Net.LanSkipReason);
    }
}
