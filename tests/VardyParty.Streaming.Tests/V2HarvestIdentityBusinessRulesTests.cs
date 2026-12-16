using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.Streaming.Tests.Timeline;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Business rule (Jon, 15 Dec 2026: "toggling VPN on/off shouldn't matter"): a V2 harvest
/// (chips, playlists, rewritten segment URLs and their tokens) is valid ONLY for the route
/// (VPN or direct) and the LocalService instance that minted it, and ONLY for a bounded time
/// (<see cref="V2HarvestSession.VerdictMemory"/>, 60s, docs/STREAM_PLAYBACK_RULES.md).
/// When any of them changes the next V2 request does a fresh harvest instead of replaying.
/// <para>
/// Tiers in this file: the business-rule tier runs the service against a scripted handler (some of
/// it through the real discovery announcement parse, endpoint policy and trust); the e2e tier runs
/// the real Client path over HTTP against a fake LocalService on 127.0.0.1. Production builds ONE
/// <see cref="V2HarvestHub"/> and a NEW <see cref="LocalLanPlayService"/> for every consumer (the
/// resolver, ApiService, the prewarmer, the rediscovery adapter), so the topology tests below use
/// two instances over one hub; a single-instance test cannot see a per-instance identity.
/// </para>
/// </summary>
public sealed class V2HarvestIdentityBusinessRulesTests
{
    private const string Page = "https://streams.example.test/identity-match";
    private const string Health = """{"capabilities":["play.stream","v2","v2.chrome"],"version":"1.2.0"}""";
    private const string OneChip = """
        {"type":"chips","streams":["Chip A"],"selectedStream":"Chip A"}
        {"type":"chip","label":"Chip A","url":"https://cdn.example.test/a.m3u8"}
        {"type":"done"}
        """;

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---- business-rule tier (scripted handler) ----

    [Fact]
    public async Task AV2HarvestIsValidOnlyForTheLocalServiceInstanceThatMintedIt_WhenTheInstanceChanges_TheNextRequestHarvestsAfresh()
    {
        // Arrange
        var rig = Rig.Scripted(_fixture);
        rig.Service.NoteServiceInstance("machine-a");
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();
        rig.RequirePosts(1);

        // Act
        rig.Service.NoteServiceInstance("machine-b");
        var listed = rig.Service.ListedV2Chips(Page);
        await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Empty(listed);
        Assert.Equal(2, rig.Posts);
    }

    [Fact]
    public async Task AV2HarvestIsValidOnlyForTheLocalServiceThatMintedIt_WhenTheServiceWasLostAndRediscovered_TheNextRequestHarvestsAfresh()
    {
        // Arrange - the endpoint is the same URL afterwards (a restart on the same port): only the
        // Client's own loss of the endpoint tells it the process may be a new one.
        var rig = Rig.Scripted(_fixture);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        var availability = await rig.LoseTheServiceAndRediscoverItAsync(rig.Service);
        await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.All(availability, available => Assert.False(available));
        Assert.Equal(2, rig.Posts);
    }

    [Fact]
    public async Task AV2HarvestIsValidOnlyForABoundedTime_AfterTheVerdictMemory_TheNextRequestHarvestsAfresh()
    {
        // Arrange
        var rig = Rig.Scripted(_fixture);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        rig.Clock.Advance(V2HarvestSession.VerdictMemory);
        var listed = rig.Service.ListedV2Chips(Page);
        await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Empty(listed);
        Assert.Equal(2, rig.Posts);
    }

    [Fact]
    public async Task AV2HarvestIsReusedWhileTheRouteTheInstanceAndTheTimeAreUnchanged()
    {
        // Arrange
        var rig = Rig.Scripted(_fixture);
        rig.Service.NoteServiceInstance("machine-a");
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        rig.Service.NoteServiceInstance("machine-a");
        rig.Clock.Advance(V2HarvestSession.VerdictMemory - TimeSpan.FromSeconds(1));
        var listed = rig.Service.ListedV2Chips(Page);
        var chip = await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(["Chip A"], listed);
        Assert.Equal("https://cdn.example.test/a.m3u8", chip?.Url);
        Assert.Equal(1, rig.Posts);
    }

    [Fact]
    public async Task TheReuseDecisionOfAFinishedHarvestIsLogged_WithAgeRouteAndIdentity_AndNoUrlOrToken()
    {
        // Arrange
        var logger = new CapturingLogger();
        var rig = Rig.Scripted(_fixture, logger);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));

        // Act
        await rig.ResolveChipAsync("Chip A");
        rig.Clock.Advance(V2HarvestSession.VerdictMemory);
        await rig.ResolveChipAsync("Chip A");

        // Assert
        var decisions = logger.Messages.Where(m => m.Contains("V2 harvest reused") || m.Contains("V2 harvest not reused")).ToList();
        Assert.Contains(decisions, m => m.Contains("V2 harvest reused: age 10s of 60s, harvest route") && m.Contains("local service identity matched"));
        Assert.Contains(decisions, m => m.Contains("V2 harvest not reused: age 70s"));
        Assert.DoesNotContain(decisions, m => m.Contains(Page) || m.Contains("cdn.example.test") || m.Contains("192.168."));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AV2PlaylistIsStampedWithTheRouteRequestedWhenItsHarvestStarted_NotTheRouteWantedNow(bool wantsVpnAtHarvest)
    {
        // Arrange - the stamp is the route the Client ASKED for (the VPN wish, not tunnel state). The
        // harvest is retired when the wish flips, and the 60s age bound is the backstop if the stamp and
        // the tokens ever disagree.
        var rig = Rig.Scripted(_fixture);
        rig.Connection.WantsVpn = wantsVpnAtHarvest;
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        var chip = await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(wantsVpnAtHarvest, chip?.ResolvedUnderVpn);
    }

    // ---- business-rule tier: the production topology (two instances, one hub) ----

    [Fact]
    public async Task TwoInstancesOverOneHub_WhenTheSecondAsksAfterTheFirstMinted_ReusesTheHarvest_AndPostsOnce()
    {
        // Arrange
        var rig = Rig.Scripted(_fixture);
        var other = rig.NewInstance();
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        var listedByOther = other.ListedV2Chips(Page);
        var chip = await rig.ResolveChipAsync(other, "Chip A");

        // Assert
        Assert.Equal(["Chip A"], listedByOther);
        Assert.Equal("https://cdn.example.test/a.m3u8", chip?.Url);
        Assert.Equal(1, rig.Posts);
    }

    [Fact]
    public async Task TwoInstancesOverOneHub_WhenOneLostTheServiceAndAFreshInstanceAsks_RetiresOnce_AndThenNeitherPingPongs()
    {
        // Arrange - A loses the service (epoch 1) and rediscovers the same URL; B is built afterwards, like
        // every transient consumer that starts later. Per-instance counters would leave B at epoch 0 for
        // the life of the process and every call would retire the other's harvest.
        var rig = Rig.Scripted(_fixture);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();
        await rig.LoseTheServiceAndRediscoverItAsync(rig.Service);
        var other = rig.NewInstance();

        // Act
        await rig.ResolveChipAsync(other, "Chip A");
        await rig.HarvestDoneAsync();
        var urls = new List<string?>();
        for (var turn = 0; turn < 3; turn++)
        {
            urls.Add((await rig.ResolveChipAsync(rig.Service, "Chip A"))?.Url);
            urls.Add((await rig.ResolveChipAsync(other, "Chip A"))?.Url);
        }

        // Assert - one harvest before the loss and exactly one after it, however the instances alternate.
        Assert.Equal(2, rig.Posts);
        Assert.All(urls, url => Assert.Equal("https://cdn.example.test/a.m3u8", url));
        Assert.Equal(other.CurrentServiceIdentityForTests, rig.Service.CurrentServiceIdentityForTests);
    }

    [Fact]
    public async Task TwoInstancesOverOneHub_WhenOneInstanceRediscovers_BothForgetTheStaleEndpoint()
    {
        // Arrange
        var rig = Rig.Scripted(_fixture);
        var other = rig.NewInstance();
        other.DiscoverOverrideForTests = _ => Task.FromResult<string?>("https://192.168.1.21:5020");

        // Act
        var url = await other.RediscoverAsync();

        // Assert
        Assert.Equal("https://192.168.1.21:5020", url);
        Assert.Equal("https://192.168.1.21:5020", rig.Service.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task AV2HarvestIsValidOnlyForTheInstanceTheServiceAnnounced_ARestartOnTheSameEndpointWithANewInstance_RetiresItOnce()
    {
        // Arrange - the new instance id comes through the real discovery announcement parse, the real
        // endpoint policy and a real trust, on the SAME https endpoint (a restart on the same port).
        var rig = Rig.Announced(_fixture);
        var other = rig.NewInstance();
        rig.Announcements.Set(Announcement(Rig.LanHost, "machine-a", Rig.Sha));
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();
        rig.Announcements.Set(Announcement(Rig.LanHost, "machine-b", Rig.Sha));
        rig.HealthAnswers = false;

        // Act - the service is briefly unreachable, so the Client asks the LAN where it is.
        var unreachable = await other.IsAvailableAsync();
        rig.HealthAnswers = true;
        await rig.ResolveChipAsync(other, "Chip A");
        await rig.ResolveChipAsync(rig.Service, "Chip A");
        await rig.ResolveChipAsync(other, "Chip A");

        // Assert
        Assert.False(unreachable);
        Assert.Equal(2, rig.Posts);
    }

    [Theory]
    [InlineData("pin-refused-host")]
    [InlineData("cleartext-only")]
    [InlineData("pin-refused-host-then-the-trusted-service")]
    public async Task AV2HarvestIsNotRetired_WhenAnAnnouncementIsNotAccepted_NeitherASecondHostNorACleartextReplyChangesTheIdentity(string kind)
    {
        // Arrange
        var rig = Rig.Announced(_fixture);
        var other = rig.NewInstance();
        rig.Announcements.Set(Announcement(Rig.LanHost, "machine-a", Rig.Sha));
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();
        var identityBefore = rig.Service.CurrentServiceIdentityForTests;
        var refusedHost = Announcement(Rig.OtherHost, "machine-z", Rig.OtherSha);
        LocalServiceAnnouncement[] replies = kind switch
        {
            "cleartext-only" => new[] { Announcement(Rig.OtherHost, "machine-z", Rig.OtherSha, httpsPort: 0) },
            "pin-refused-host-then-the-trusted-service" => new[] { refusedHost, Announcement(Rig.LanHost, "machine-a", Rig.Sha) },
            _ => new[] { refusedHost },
        };
        rig.Announcements.Set(replies);
        rig.HealthAnswers = false;

        // Act - the Client looks around the LAN (a failed health check starts a direct probe).
        await other.IsAvailableAsync();
        rig.HealthAnswers = true;
        await rig.ResolveChipAsync(other, "Chip A");
        await rig.ResolveChipAsync(rig.Service, "Chip A");

        // Assert
        Assert.Equal(identityBefore, rig.Service.CurrentServiceIdentityForTests);
        Assert.Equal(1, rig.Posts);
    }

    // ---- e2e tier: the real LocalLanPlayService over HTTP to a fake LocalService on 127.0.0.1 ----

    [Fact]
    public async Task E2E_UnchangedIdentityRouteAndAge_ReusesTheHarvest_WithoutAnotherPostV2()
    {
        // Arrange
        await using var host = FakeLocalService.Start("ls-1");
        var rig = Rig.OverHttp(_fixture, host);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        var chip = await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(1, host.PostV2Count);
        Assert.Equal("https://cdn.example.test/ls-1/a.m3u8", chip?.Url);
    }

    [Fact]
    public async Task E2E_LocalServiceRestarted_NewInstance_NextV2RequestPostsToTheNewLocalService()
    {
        // Arrange
        await using var first = FakeLocalService.Start("ls-1");
        await using var second = FakeLocalService.Start("ls-2");
        var rig = Rig.OverHttp(_fixture, first);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act - ls-1 goes away; the Client loses it, then discovery finds the restarted service.
        await first.StopAsync();
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            await rig.Service.IsAvailableAsync();
        rig.Service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(second.BaseUrl);
        var chip = await rig.ResolveChipAsync("Chip A");

        // Assert - never ls-1's harvest replayed: a fresh POST /v2 reached the new service.
        Assert.Equal(1, first.PostV2Count);
        Assert.Equal(1, second.PostV2Count);
        Assert.Equal("https://cdn.example.test/ls-2/a.m3u8", chip?.Url);
    }

    [Fact]
    public async Task E2E_VpnWishFlipped_NextV2RequestPostsAfresh()
    {
        // Arrange
        await using var host = FakeLocalService.Start("ls-1");
        var rig = Rig.OverHttp(_fixture, host);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        rig.Connection.WantsVpn = false;
        await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(2, host.PostV2Count);
    }

    [Fact]
    public async Task E2E_HarvestAgedPastTheLimit_NextV2RequestPostsAfresh()
    {
        // Arrange
        await using var host = FakeLocalService.Start("ls-1");
        var rig = Rig.OverHttp(_fixture, host);
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        rig.Clock.Advance(V2HarvestSession.VerdictMemory + TimeSpan.FromSeconds(1));
        await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(2, host.PostV2Count);
    }

    [Fact]
    public async Task E2E_TwoInstancesOverOneHub_TheSecondReusesTheFirstsHarvest_AndTheServiceSeesOnePostV2()
    {
        // Arrange
        await using var host = FakeLocalService.Start("ls-1");
        var rig = Rig.OverHttpAnnounced(_fixture, host);
        var other = rig.NewInstance();
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        var chip = await rig.ResolveChipAsync(other, "Chip A");

        // Assert
        Assert.Equal(1, host.PostV2Count);
        Assert.Equal("https://cdn.example.test/ls-1/a.m3u8", chip?.Url);
    }

    [Fact]
    public async Task E2E_TwoInstancesOverOneHub_LocalServiceRestartsOnTheSamePortWithANewInstanceId_OneFreshPostV2ReachesTheNewProcess()
    {
        // Arrange - the fake keeps its port (the endpoint URL never changes); the restart is visible only
        // as a new instance id in the real announcement the Client parses. What this tier cannot do is TLS:
        // the endpoint policy and pin are exercised for real (certificate probe seam), the transport is
        // rewritten to plain HTTP on 127.0.0.1.
        await using var first = FakeLocalService.Start("ls-1");
        var port = first.Port;
        var rig = Rig.OverHttpAnnounced(_fixture, first);
        var other = rig.NewInstance();
        rig.Announcements.Set(Announcement(Rig.LanHost, "machine-a", Rig.Sha));
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act - ls-1 stops; the new process announces itself first (UDP), then its HTTP listener is up.
        await first.StopAsync();
        rig.Announcements.Set(Announcement(Rig.LanHost, "machine-b", Rig.Sha));
        var unreachable = await other.IsAvailableAsync();
        await using var second = FakeLocalService.Start("ls-2", port);
        var fromOther = await rig.ResolveChipAsync(other, "Chip A");
        var fromFirstInstance = await rig.ResolveChipAsync(rig.Service, "Chip A");
        var fromOtherAgain = await rig.ResolveChipAsync(other, "Chip A");

        // Assert - ls-1's harvest was never replayed, and the two instances did not ping-pong.
        Assert.False(unreachable);
        Assert.Equal(1, first.PostV2Count);
        Assert.Equal(1, second.PostV2Count);
        Assert.Equal("https://cdn.example.test/ls-2/a.m3u8", fromOther?.Url);
        Assert.Equal("https://cdn.example.test/ls-2/a.m3u8", fromFirstInstance?.Url);
        Assert.Equal("https://cdn.example.test/ls-2/a.m3u8", fromOtherAgain?.Url);
    }

    // ---- rigs ----

    private static LocalServiceAnnouncement Announcement(string host, string instanceId, string sha, int httpsPort = 5020) =>
        new(host, $$"""
            {"type":"{{DiscoveryProtocol.ResponseType}}","httpPort":5019,"httpsPort":{{httpsPort}},"certSha256":"{{sha}}","instanceId":"{{instanceId}}","capabilities":["play.stream","v2","v2.chrome"],"version":"1.2.0"}
            """);

    private sealed class Rig
    {
        public const string Endpoint = "http://10.0.0.4:5070";
        public const string LanHost = "192.168.1.20";
        public const string OtherHost = "192.168.1.30";

        public static readonly string Sha = new('a', 64);
        public static readonly string OtherSha = new('b', 64);

        private Func<LocalLanPlayService> _create = () => throw new InvalidOperationException("The rig was not built.");

        public required LocalLanPlayService Service { get; init; }

        public required LocalServiceConnection Connection { get; init; }

        public required MilestoneClock Clock { get; init; }

        public required V2HarvestHub Hub { get; init; }

        public required StaticLocalServiceAnnouncementSource Announcements { get; init; }

        /// <summary>What a scripted (non-announced) discovery finds; null until a test lets the Client rediscover it.</summary>
        public string? Discoverable { get; set; }

        public bool HealthAnswers { get; set; } = true;

        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public void RequirePosts(int expected)
        {
            if (Posts != expected)
                throw new InvalidOperationException($"Arrange expected {expected} POST /v2 so far, saw {Posts}.");
        }

        /// <summary>Another consumer of the app's one hub, like the resolver next to ApiService in production.</summary>
        public LocalLanPlayService NewInstance() => _create();

        public Task<M3U8Response?> ResolveSeedAsync() =>
            Service.ResolveM3U8UrlAsync(Page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        public Task<M3U8Response?> ResolveChipAsync(string chip) => ResolveChipAsync(Service, chip);

        public Task<M3U8Response?> ResolveChipAsync(LocalLanPlayService service, string chip) =>
            service.ResolveM3U8UrlAsync(Page, playerStreamName: chip, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        /// <summary>The background read must have stamped its completion before the clock moves.</summary>
        public Task HarvestDoneAsync() => Hub.Harvest!.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(10));

        /// <summary>
        /// Repeated connection failures until the Client forgets the endpoint, then a discovery that
        /// finds the same URL again (a restart on the same port).
        /// </summary>
        public async Task<List<bool>> LoseTheServiceAndRediscoverItAsync(LocalLanPlayService service)
        {
            HealthAnswers = false;
            var availability = new List<bool>();
            for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
                availability.Add(await service.IsAvailableAsync());
            HealthAnswers = true;
            Discoverable = Endpoint;
            return availability;
        }

        public static Rig Scripted(IFixture fixture, ILogger<LocalLanPlayService>? logger = null) => Build(fixture, announced: false, logger);

        /// <summary>Scripted transport, but discovery is a real announcement parse over a real trust.</summary>
        public static Rig Announced(IFixture fixture) => Build(fixture, announced: true, logger: null);

        private static Rig Build(IFixture fixture, bool announced, ILogger<LocalLanPlayService>? logger)
        {
            var connection = fixture.Create<LocalServiceConnection>();
            var clock = new MilestoneClock(Start);
            var hub = new V2HarvestHub();
            var announcements = new StaticLocalServiceAnnouncementSource();
            var trust = announced ? new LocalServiceTrust(new InMemoryLocalServiceTrustStore()) : null;
            Rig? rig = null;
            var http = new HttpClient(new ScriptHandler(request =>
            {
                var path = request.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/health", StringComparison.Ordinal))
                {
                    if (!rig!.HealthAnswers)
                        throw new HttpRequestException("refused", new SocketException(10061));
                    return Json(Health);
                }

                Interlocked.Increment(ref rig!._posts);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(OneChip + "\n", Encoding.UTF8, V2Ndjson.ContentType)
                };
            }));

            LocalLanPlayService Create(bool first)
            {
                var service = NewService(http, connection, clock, hub, trust, announced ? announcements : null, logger);
                if (announced)
                {
                    service.ProbeCertificate = (host, _, _) =>
                        Task.FromResult<string?>(string.Equals(host, OtherHost, StringComparison.Ordinal) ? OtherSha : Sha);
                }
                else
                {
                    if (first)
                        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
                    service.DiscoverOverrideForTests = _ => Task.FromResult(rig!.Discoverable);
                }

                return service;
            }

            rig = new Rig
            {
                Service = Create(first: true),
                Connection = connection,
                Clock = clock,
                Hub = hub,
                Announcements = announcements,
            };
            rig._create = () => Create(first: false);
            return rig;
        }

        public static Rig OverHttp(IFixture fixture, FakeLocalService host)
        {
            var connection = fixture.Create<LocalServiceConnection>();
            var clock = new MilestoneClock(Start);
            var hub = new V2HarvestHub();
            var service = NewService(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, connection, clock, hub, null, null, null);
            service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(host.BaseUrl);
            service.EndpointsForTests.Remember(host.BaseUrl, DateTimeOffset.UtcNow);
            return new Rig { Service = service, Connection = connection, Clock = clock, Hub = hub, Announcements = new() };
        }

        /// <summary>
        /// Real HTTP to the fake, but every instance discovers through the real announcement parse, the
        /// real endpoint policy and a real trust. The announced https endpoint is rewritten to the fake's
        /// plain-HTTP port on 127.0.0.1 (no TLS in this tier).
        /// </summary>
        public static Rig OverHttpAnnounced(IFixture fixture, FakeLocalService host)
        {
            var connection = fixture.Create<LocalServiceConnection>();
            var clock = new MilestoneClock(Start);
            var hub = new V2HarvestHub();
            var trust = new LocalServiceTrust(new InMemoryLocalServiceTrustStore());
            var announcements = new StaticLocalServiceAnnouncementSource();
            announcements.Set(Announcement(LanHost, "machine-a", Sha));
            var port = host.Port;
            LocalLanPlayService Create()
            {
                var service = NewService(
                    new HttpClient(new RewriteToFakeHandler(port)) { Timeout = TimeSpan.FromSeconds(10) },
                    connection, clock, hub, trust, announcements, null);
                service.ProbeCertificate = (_, _, _) => Task.FromResult<string?>(Sha);
                return service;
            }

            var rig = new Rig { Service = Create(), Connection = connection, Clock = clock, Hub = hub, Announcements = announcements };
            rig._create = Create;
            return rig;
        }

        private static LocalLanPlayService NewService(
            HttpClient http,
            LocalServiceConnection connection,
            MilestoneClock clock,
            V2HarvestHub hub,
            ILocalServiceTrust? trust,
            ILocalServiceAnnouncementSource? announcements,
            ILogger<LocalLanPlayService>? logger)
        {
            var service = new LocalLanPlayService(
                http,
                Options.Create(new GamesApiSettings
                {
                    CallTimeoutSeconds = 5,
                    MaxRetries = 0,
                    RefreshSchedule = 60,
                    M3U8CallTimeoutSeconds = 5
                }),
                Array.Empty<IPlaybackTransportPlugin>(),
                logger ?? NullLogger<LocalLanPlayService>.Instance,
                connection: connection,
                mpHub: hub,
                localServiceTrust: trust,
                announcements: announcements);
            service.Time = clock;
            service.DelayAsync = (_, _) => Task.CompletedTask;
            return service;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class CapturingLogger : ILogger<LocalLanPlayService>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                    return _messages.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
                _messages.Add(formatter(state, exception));
        }
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(next(request));
    }

    /// <summary>Sends whatever the Client addressed to the LAN LocalService to the fake's port on 127.0.0.1.</summary>
    private sealed class RewriteToFakeHandler(int port) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var original = request.RequestUri!;
            request.RequestUri = new UriBuilder(Uri.UriSchemeHttp, "127.0.0.1", port, original.AbsolutePath, original.Query).Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>A LocalService stand-in: a real HTTP server on 127.0.0.1 (a random free port unless one is given).</summary>
    private sealed class FakeLocalService : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _name;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _postV2;

        private FakeLocalService(string name, int port)
        {
            _name = name;
            _listener = Listen(port);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{Port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public int Port { get; }

        public int PostV2Count => Volatile.Read(ref _postV2);

        public static FakeLocalService Start(string name, int port = 0) => new(name, port);

        /// <summary>A restart on the same port can race the old socket's release: retry briefly.</summary>
        private static TcpListener Listen(int port)
        {
            for (var attempt = 0; ; attempt++)
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    listener.Start();
                    return listener;
                }
                catch (SocketException) when (port != 0 && attempt < 50)
                {
                    listener.Stop();
                    Thread.Sleep(100);
                }
            }
        }

        public async Task StopAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* the loop ends on the stop */ }
        }

        public async ValueTask DisposeAsync() => await StopAsync();

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var (requestLine, contentLength) = await ReadHeadAsync(stream);
                    var body = new byte[contentLength];
                    for (var read = 0; read < contentLength;)
                        read += await stream.ReadAsync(body.AsMemory(read), _stop.Token);

                    string contentType;
                    string payload;
                    if (requestLine.StartsWith("GET /health", StringComparison.Ordinal))
                    {
                        contentType = "application/json";
                        payload = Health;
                    }
                    else if (requestLine.StartsWith("POST /v2", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _postV2);
                        contentType = V2Ndjson.ContentType;
                        payload = OneChip.Replace("https://cdn.example.test/a.m3u8", $"https://cdn.example.test/{_name}/a.m3u8") + "\n";
                    }
                    else
                    {
                        contentType = "application/json";
                        payload = "{}";
                    }

                    var bytes = Encoding.UTF8.GetBytes(payload);
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                    await stream.WriteAsync(bytes, _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // The client went away or the server was stopped.
                }
            }
        }

        private async Task<(string RequestLine, int ContentLength)> ReadHeadAsync(NetworkStream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0)
                    break;
                head.Append((char)one[0]);
            }

            var lines = head.ToString().Split("\r\n");
            var contentLength = 0;
            foreach (var line in lines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line["Content-Length:".Length..].Trim());
            }

            return (lines[0], contentLength);
        }
    }
}
