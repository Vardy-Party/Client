using VardyParty.Protocol.Conformance.Tests.Harness;

namespace VardyParty.Protocol.Conformance.Tests.Scenarios;

/// <summary>Claim lifetime with no timer, binary to binary.</summary>
[Collection(nameof(BinaryCollection))]
[Trait("Category", "Conformance")]
[Trait("Layer", "binary")]
public sealed class GraceScenarios
{
    [Fact]
    [Trait("Protocol", "SRV-GR-02")]
    public Task UnseenOwner_ClaimIsHeldPastTheGrace_NoTimerReleasesIt() =>
        Catalogue.RunAsync("B2B-GR-01", "server", async () =>
        {
            // Arrange: a claim whose holder never attaches, so no Owner is ever seen live.
            await using var rig = await Rig.StartAsync();
            await Scripted.ParkClaimAsync(rig);
            var before = await rig.StatusAsync();
            Assert.True(Rig.Flag(before, "enabled"), "claim was not enabled before the wait");

            // Act: wait past OwnerGoneGrace (30 s) with a margin.
            await Task.Delay(TimeSpan.FromSeconds(35));

            // Assert: still enabled, nothing released it, and no release reason was set.
            var after = await rig.StatusAsync();
            Assert.True(Rig.Flag(after, "enabled"), "an unseen Owner's claim was released by a timer");
            Assert.Null(after["releaseReason"]?.GetValue<string>());
        });
}

/// <summary>Self-test and hop reporting, binary to binary.</summary>
[Collection(nameof(BinaryCollection))]
[Trait("Category", "Conformance")]
[Trait("Layer", "binary")]
public sealed class MessageScenarios
{
    private static readonly string[] Hops = ["conf.valid", "connection.id", "tunnel.connected", "exit.ready", "proxy.open", "egress.probe"];

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public Task SelfTest_WithoutATunnel_NamesTheFailedHop() =>
        Catalogue.RunAsync("B2B-MSG-01", "server", async () =>
        {
            // Arrange: an enabled claim whose holder never attaches a tunnel.
            await using var rig = await Rig.StartAsync();
            await Scripted.ParkClaimAsync(rig, "scripted-holder");
            using var client = rig.Server.PinnedClient(rig.Bearer, "scripted-holder");

            // Act
            var (status, body) = await Scripted.SendAsync(client, HttpMethod.Post, "/vpn/self-test", new { });
            var report = System.Text.Json.Nodes.JsonNode.Parse(body)!.AsObject();

            // Assert: not ok, the failed hop is named, and that hop appears in the report as failed.
            Assert.NotEqual(200, status);
            Assert.False(report["ok"]!.GetValue<bool>(), body);
            var failed = report["failedHop"]?.GetValue<string>();
            Assert.Contains(failed, Hops);
            var hop = report["hops"]!.AsArray().Single(h => h!["id"]!.GetValue<string>() == failed);
            Assert.False(hop!["ok"]!.GetValue<bool>(), body);
        });
}
