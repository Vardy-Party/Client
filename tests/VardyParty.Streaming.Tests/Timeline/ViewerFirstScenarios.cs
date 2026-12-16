using System;
using System.Linq;
using VardyParty.Kernel;
using static VardyParty.Streaming.Tests.Timeline.Expect;

namespace VardyParty.Streaming.Tests.Timeline;

/// <summary>
/// Viewer-first finding-streams business-rule scenarios on a mocked timeline.
/// Covers TCP block, slow LocalService, v2 kickoff offsets, and mid-game v1 hosts
/// going offline then online. Run by <see cref="ViewerFirstRulesTests"/>.
/// </summary>
internal static class ViewerFirstScenarios
{
    // ---- kickoff / infrastructure ----

    /// <summary>
    /// TCP/IP block for 90s, then clear. One FB row that is healthy after the block.
    /// With no backup, CDN rechecks stay on the 30s floor so first play is soon after clear,
    /// not after climbing to the 10-minute ladder.
    /// </summary>
    public static ProbeScenario TcpBlockThenClear() => ProbeScenario.Named(
            "TCP block 90s then clear: first play soon after clear (no 10m ladder)")
        .KickoffAtSeconds(-1800)
        .TcpBlockedUntil(90)
        .Fb("north", Play.HealthyAt(4), retry: Play.HealthyAt(4))
        .ThenCdnRecheckLoop()
        .StopAt(240);

    /// <summary>Slow LocalService /play on dead FB beside a healthy row — still finds a picture.</summary>
    public static ProbeScenario SlowLocalService() => ProbeScenario.Named(
            "Slow LocalService: dead FB ~20s beside healthy FB")
        .KickoffAtSeconds(-1800)
        .Fb("slow-dead", Play.Dead())
        .Fb("slow-dead-2", Play.Dead())
        .Fb("ok", Play.HealthyAt(8))
        .StopAt(90);

    /// <summary>v2 already answering 30 min before kickoff — early first play; no sweep required.</summary>
    public static ProbeScenario V2ThirtyMinBefore() => ProbeScenario.Named(
            "v2 online 30 min before kickoff")
        .KickoffAtSeconds(1800)
        .Mp("v2", V2Script.Normal(["A", "B", "C"]))
        .DeadFb("d1", "d2", "d3")
        .StopAt(60);

    /// <summary>v2 comes online just before kickoff while finding is already running.</summary>
    public static ProbeScenario V2JustBeforeKickoff() => ProbeScenario.Named(
            "v2 online just before kickoff (t+25, kickoff t+40)")
        .KickoffAtSeconds(40)
        .Mp("v2", V2Script.Normal(["HD", "SD"]), onlineFrom: 25)
        .DeadFb("d1", "d2")
        .StopAt(90);

    /// <summary>
    /// Live bug clone: High-recommended dead FB rows burn slots; v2 only answers from kickoff.
    /// </summary>
    public static ProbeScenario V2AtKickoff() => ProbeScenario.Named(
            "v2 online at kickoff behind dead High FB rows")
        .KickoffAtSeconds(30)
        .Fb("h0", Play.Dead()).Recommend("h0")
        .Fb("h1", Play.Dead()).Recommend("h1")
        .Fb("h2", Play.Dead()).Recommend("h2")
        .Fb("h3", Play.Dead()).Recommend("h3")
        .Mp("v2", V2Script.Normal(["Alpha", "Bravo"]), onlineFrom: 30)
        .DeadFb("f0", "f1")
        .StopAt(120);

    /// <summary>v2 comes online ~3 min after kickoff (scaled: t+90).</summary>
    public static ProbeScenario V2ThreeMinAfter() => ProbeScenario.Named(
            "v2 online ~3 min after kickoff")
        .KickoffAtSeconds(0)
        .Mp("v2", V2Script.Normal(["A", "B"]), onlineFrom: 90)
        .DeadFb("d1", "d2", "d3", "d4")
        .ThenCdnRecheckLoop()
        .StopAt(200);

    /// <summary>Buried v2 with TCP block that clears at kickoff.</summary>
    public static ProbeScenario LiveBugCloneCdnThenV2() => ProbeScenario.Named(
            "Live bug clone: CDN block then v2 at kickoff")
        .KickoffAtSeconds(60)
        .TcpBlockedUntil(60)
        .Mp("v2", V2Script.Normal(["Chip A", "Chip B"]), onlineFrom: 60)
        .Fb("fb-a", Play.HealthyAt(5), retry: Play.HealthyAt(5))
        .DeadFb("d1", "d2", "d3")
        .ThenCdnRecheckLoop()
        .StopAt(200);

    // ---- mid-game v1 host lifecycle (live sweep) ----

    /// <summary>
    /// Playing on one healthy FB; a second v1 host was dark at open and comes online mid-game.
    /// Live sweep must bring it into the pool as a backup without a 10-minute wait.
    /// </summary>
    public static ProbeScenario V1HostComesOnlineMidGame() => ProbeScenario.Named(
            "v1 host dark at open, online mid-game → sweep adds backup")
        .KickoffAtSeconds(0)
        .Fb("playing", Play.HealthyAt(5))
        .Fb("late-host", Play.HealthyAt(4), onlineFrom: 70)
        .DeadFb("d1")
        .WithLiveSweep()
        .StopAt(160);

    /// <summary>
    /// Two hosts: first playable, second CDN-unreachable on first ask then healthy on recheck.
    /// While hunting a backup, the 30s CDN floor must recover the second host.
    /// </summary>
    public static ProbeScenario V1HostCdnBlockThenRecovers() => ProbeScenario.Named(
            "v1 CDN-unreachable host recovers while another plays")
        .KickoffAtSeconds(0)
        .Fb("playing", Play.HealthyAt(5))
        .Fb("blocked", Play.CdnUnreachableAt(4), retry: Play.HealthyAt(4))
        .ThenCdnRecheckLoop()
        .StopAt(100);

    /// <summary>
    /// Only one host answers at open; a second v1 comes online after kickoff while still
    /// hunting a backup (working &lt; 2) — ScanFloor / kickoff-aware sweep must add it.
    /// </summary>
    public static ProbeScenario V1BackupAppearsAfterKickoff() => ProbeScenario.Named(
            "sole playable at open; second v1 online after kickoff")
        .KickoffAtSeconds(20)
        .Fb("only", Play.HealthyAt(6))
        .Fb("backup", Play.HealthyAt(5), onlineFrom: 55)
        .DeadFb("d1", "d2")
        .WithLiveSweep()
        .StopAt(140);

    /// <summary>
    /// Several v1 hosts dead at open; one comes online later and becomes first picture
    /// (no early healthy row). Sweep + OnlineFrom must deliver first play without 10m CDN.
    /// </summary>
    public static ProbeScenario V1AllDarkThenOneComesOnline() => ProbeScenario.Named(
            "all v1 dark at open; one comes online → first play")
        .KickoffAtSeconds(0)
        .Fb("a", Play.Dead())
        .Fb("b", Play.Dead())
        .Fb("c", Play.HealthyAt(5), onlineFrom: 80)
        .WithLiveSweep()
        .StopAt(180);

    /// <summary>
    /// Viewer has a picture and a backup; a third v1 host comes online later. Strategy should
    /// still eventually ask it (rest-after-backup path) so Next can use it — not leave it forever.
    /// </summary>
    public static ProbeScenario V1ThirdHostWhileBackupExists() => ProbeScenario.Named(
            "picture + backup already; third v1 comes online under rest")
        .KickoffAtSeconds(0)
        .Fb("ch1", Play.HealthyAt(4))
        .Fb("ch2", Play.HealthyAt(5))
        .Fb("ch3", Play.HealthyAt(4), onlineFrom: 90)
        .WithLiveSweep()
        .StopAt(400);

    /// <summary>
    /// v1 host fails first pass (no playlist), comes online; v2 already playable. Sweep must
    /// still bring the recovered v1 in as an extra channel.
    /// </summary>
    public static ProbeScenario V1RecoversBesideWorkingV2() => ProbeScenario.Named(
            "v2 playable; dark v1 recovers mid-game via sweep")
        .KickoffAtSeconds(0)
        .Mp("v2", V2Script.Normal(["HD"]))
        .Fb("late-v1", Play.HealthyAt(4), onlineFrom: 75)
        .DeadFb("d1")
        .WithLiveSweep()
        .StopAt(160);

    /// <summary>
    /// Two v1 hosts: both CDN-unreachable at open (block), both clear together. No-backup
    /// 30s floor should get first play soon after clear; second joins as backup.
    /// </summary>
    public static ProbeScenario V1TwoHostsBothBlockedThenClear() => ProbeScenario.Named(
            "two v1 hosts TCP-blocked then clear → picture + backup")
        .KickoffAtSeconds(0)
        .TcpBlockedUntil(60)
        .Fb("h1", Play.HealthyAt(4), retry: Play.HealthyAt(4))
        .Fb("h2", Play.HealthyAt(5), retry: Play.HealthyAt(5))
        .ThenCdnRecheckLoop()
        .WithLiveSweep()
        .StopAt(180);

    // ---- traps: obscure timings / wrong assumptions ----

    /// <summary>
    /// Trap: priority v2 ask ends with firstPassDone; a v2 page that only answers after a long
    /// dead-FB first pass must still be found by the live sweep (not lost between the two).
    /// </summary>
    public static ProbeScenario V2OnlineOnlyAfterFirstPassEnds() => ProbeScenario.Named(
            "v2 online only after first pass ends → live sweep finds it")
        .KickoffAtSeconds(0)
        .Fb("h0", Play.Dead()).Recommend("h0")
        .Fb("h1", Play.Dead()).Recommend("h1")
        .Fb("h2", Play.Dead()).Recommend("h2")
        .Fb("h3", Play.Dead()).Recommend("h3")
        .Mp("v2", V2Script.Normal(["Late"]), onlineFrom: 95)
        .WithLiveSweep()
        .StopAt(200);

    /// <summary>
    /// Trap: kickoff == ScanFloor (30s); host comes online at kickoff. Must not zero-delay
    /// hammer, and must still get the host within a ScanFloor after kickoff.
    /// </summary>
    public static ProbeScenario KickoffExactlyScanFloorHostComesOnline() => ProbeScenario.Named(
            "kickoff == ScanFloor; v1 online at kickoff")
        .KickoffAtSeconds(30)
        .Fb("early", Play.Dead())
        .Fb("at-ko", Play.HealthyAt(4), onlineFrom: 30)
        .WithLiveSweep()
        .StopAt(120);

    /// <summary>
    /// Trap: dark page answers Failed (no playlist), not CDN Deferred — must recover via
    /// sweep ScanFloor, never sit on a multi-minute CDN ladder.
    /// </summary>
    public static ProbeScenario DarkFailedNotCdnDeferredThenOnline() => ProbeScenario.Named(
            "dark no-playlist Failed then online via sweep (not CDN)")
        .KickoffAtSeconds(0)
        .Fb("sole", Play.HealthyAt(5))
        .Fb("was-dark", Play.HealthyAt(4), onlineFrom: 65)
        .WithLiveSweep()
        .StopAt(150);

    /// <summary>
    /// Trap: OnlineFrom just inside the 45s /mp seed wait (from t=0). Chips must land without
    /// a LocalService defer that would look like a permanent miss.
    /// </summary>
    public static ProbeScenario V2OnlineJustInsideSeedWait() => ProbeScenario.Named(
            "v2 online at t+40 within 45s seed wait")
        .KickoffAtSeconds(0)
        .Mp("v2", V2Script.Normal(["InTime"]), onlineFrom: 40)
        .DeadFb("d1")
        .StopAt(90);

    /// <summary>
    /// Trap: with a picture+backup already, RestAfterBackup is 5 min — a third host that
    /// comes online at t+40 must not appear before the rest elapses (wrong assumption that
    /// ScanFloor still applies).
    /// </summary>
    public static ProbeScenario ThirdHostNotAskedDuringRestAfterBackup() => ProbeScenario.Named(
            "third host online early still waits RestAfterBackup")
        .KickoffAtSeconds(0)
        .Fb("a", Play.HealthyAt(3))
        .Fb("b", Play.HealthyAt(4))
        .Fb("c", Play.HealthyAt(3), onlineFrom: 40)
        .WithLiveSweep()
        .StopAt(400);

    public static readonly ProbeCase[] Current =
    [
        // Kickoff / infrastructure
        new(nameof(TcpBlockThenClear), "viewer-first CDN no-backup floor", TcpBlockThenClear,
            FirstPlayBy(140), FirstPlayOn("north")),
        new(nameof(SlowLocalService), "slow LS still finds a picture", SlowLocalService,
            FirstPlayBy(50), FirstPlayOn("ok")),
        new(nameof(V2ThirtyMinBefore), "v2 already live", V2ThirtyMinBefore,
            FirstPlayBy(25), ChipsQueued("v2", 1, by: 20)),
        new(nameof(V2JustBeforeKickoff), "v2 just before kickoff", V2JustBeforeKickoff,
            FirstPlayBy(55), ChipsQueued("v2", 1, by: 50)),
        new(nameof(V2AtKickoff), "v2 at kickoff behind dead Highs", V2AtKickoff,
            FirstPlayBy(70), ChipsQueued("v2", 1, by: 60)),
        new(nameof(V2ThreeMinAfter), "v2 three minutes after kickoff", V2ThreeMinAfter,
            FirstPlayBy(150), ChipsQueued("v2", 1, by: 140)),
        new(nameof(LiveBugCloneCdnThenV2), "CDN block clears at kickoff; no 10m wait", LiveBugCloneCdnThenV2,
            FirstPlayBy(120)),

        // Mid-game v1 lifecycle
        new(nameof(V1HostComesOnlineMidGame), "sweep brings late v1 as backup", V1HostComesOnlineMidGame,
            FirstPlayBy(20), FirstPlayOn("playing"), InPoolBy("late-host", 140), PoolSizeAtLeastBy(2, 140)),
        new(nameof(V1HostCdnBlockThenRecovers), "CDN-unreachable v1 recovers beside picture", V1HostCdnBlockThenRecovers,
            FirstPlayBy(20), FirstPlayOn("playing"), InPoolBy("blocked", 50), PoolSizeAtLeastBy(2, 50)),
        new(nameof(V1BackupAppearsAfterKickoff), "second v1 after kickoff while hunting backup", V1BackupAppearsAfterKickoff,
            FirstPlayBy(25), FirstPlayOn("only"), InPoolBy("backup", 120), PoolSizeAtLeastBy(2, 120)),
        new(nameof(V1AllDarkThenOneComesOnline), "dark catalog then one v1 online → picture", V1AllDarkThenOneComesOnline,
            FirstPlayBy(150), FirstPlayOn("c"), InPoolBy("c", 150)),
        new(nameof(V1ThirdHostWhileBackupExists), "third v1 under rest-after-backup still joins", V1ThirdHostWhileBackupExists,
            FirstPlayBy(20), PoolSizeAtLeastBy(2, 40), InPoolBy("ch3", 380)),
        new(nameof(V1RecoversBesideWorkingV2), "v1 recovers beside working v2", V1RecoversBesideWorkingV2,
            FirstPlayBy(30), InPoolBy("late-v1", 140), PoolSizeAtLeastBy(2, 140)),
        new(nameof(V1TwoHostsBothBlockedThenClear), "two blocked v1 clear → picture + backup", V1TwoHostsBothBlockedThenClear,
            FirstPlayBy(110), PoolSizeAtLeastBy(2, 150)),

        // Traps
        new(nameof(V2OnlineOnlyAfterFirstPassEnds), "sweep finds v2 after priority ask ends", V2OnlineOnlyAfterFirstPassEnds,
            // First pass ~80s dead Highs + ScanFloor waits before sweep reaches OnlineFrom=95.
            // The harvest that listed the chip at t+105 is 77s old when its row starts at t+182: past
            // VerdictMemory (60s) it is no longer replayed (a V2 harvest is valid for a bounded time),
            // so the chip comes from a fresh /v2 (~9s scripted LocalService latency) at ~t+191.
            // FirstPlayBy(200) is unchanged.
            FirstPlayBy(200), ChipsQueued("v2", 1, by: 195)),
        new(nameof(KickoffExactlyScanFloorHostComesOnline), "kickoff==ScanFloor still recovers host", KickoffExactlyScanFloorHostComesOnline,
            FirstPlayBy(100), InPoolBy("at-ko", 100)),
        new(nameof(DarkFailedNotCdnDeferredThenOnline), "Failed dark page recovers via sweep", DarkFailedNotCdnDeferredThenOnline,
            FirstPlayBy(20), FirstPlayOn("sole"), InPoolBy("was-dark", 140), PoolSizeAtLeastBy(2, 140)),
        new(nameof(V2OnlineJustInsideSeedWait), "OnlineFrom inside 45s seed wait", V2OnlineJustInsideSeedWait,
            FirstPlayBy(70), ChipsQueued("v2", 1, by: 65)),
        new(nameof(ThirdHostNotAskedDuringRestAfterBackup), "RestAfterBackup gates third host", ThirdHostNotAskedDuringRestAfterBackup,
            FirstPlayBy(20), PoolSizeAtLeastBy(2, 30),
            // Must NOT be in pool before rest (~300s after first pass ~10s).
            new Expectation(
                "c not in pool before RestAfterBackup (~t+310)",
                t => t.Results.Any(r => r.Key == "c" && r.Status == StreamResolutionStatus.Healthy && r.At < 280)
                    ? $"c healthy too early at {t.Results.First(r => r.Key == "c" && r.Status == StreamResolutionStatus.Healthy).At:0.#}s"
                    : null),
            InPoolBy("c", 380)),
    ];

    public static readonly ProbeCase[] Gaps = [];

    public static ProbeCase? ByName(string name) =>
        Current.Concat(Gaps).FirstOrDefault(c => c.Name == name);
}
