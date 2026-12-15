using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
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
/// (<see cref="V2HarvestSession.VerdictMemory"/>, 60s, docs/PROBE_SCHEDULING_RULES.md). When any
/// of them changes the next V2 request does a fresh harvest instead of replaying. Business-rule
/// tier runs the service against a scripted handler; the e2e tier runs the real Client path
/// against a fake LocalService HTTP server on 127.0.0.1.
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
        Assert.Equal(1, rig.Posts);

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
        rig.HealthAnswers = false;
        for (var i = 0; i < LocalLanPlayService.ConnectionFailuresBeforeInvalidate; i++)
            Assert.False(await rig.Service.IsAvailableAsync());
        rig.HealthAnswers = true;
        rig.Service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(Rig.Endpoint);

        // Act
        await rig.ResolveChipAsync("Chip A");

        // Assert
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AV2PlaylistIsStampedWithTheRouteOfTheHarvestThatMintedIt_NotTheRouteWantedNow(bool wantsVpnAtHarvest)
    {
        // Arrange - the stamp is the harvest's route; a harvest cannot outlive its route, so the stamp is right.
        var rig = Rig.Scripted(_fixture);
        rig.Connection.WantsVpn = wantsVpnAtHarvest;
        await rig.ResolveSeedAsync();
        await rig.HarvestDoneAsync();

        // Act
        var chip = await rig.ResolveChipAsync("Chip A");

        // Assert
        Assert.Equal(wantsVpnAtHarvest, chip?.ResolvedUnderVpn);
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

    // ---- rigs ----

    private sealed class Rig
    {
        public const string Endpoint = "http://10.0.0.4:5070";

        public required LocalLanPlayService Service { get; init; }

        public required LocalServiceConnection Connection { get; init; }

        public required MilestoneClock Clock { get; init; }

        public required V2HarvestHub Hub { get; init; }

        public bool HealthAnswers { get; set; } = true;

        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public Task<M3U8Response?> ResolveSeedAsync() =>
            Service.ResolveM3U8UrlAsync(Page, playerStreamName: null, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        public Task<M3U8Response?> ResolveChipAsync(string chip) =>
            Service.ResolveM3U8UrlAsync(Page, playerStreamName: chip, resolutionStrategy: "v2", source: "mp", CancellationToken.None);

        /// <summary>The background read must have stamped its completion before the clock moves.</summary>
        public Task HarvestDoneAsync() => Hub.Harvest!.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(10));

        public static Rig Scripted(IFixture fixture)
        {
            var connection = fixture.Create<LocalServiceConnection>();
            var clock = new MilestoneClock(Start);
            var hub = new V2HarvestHub();
            Rig? rig = null;
            var service = Create(
                new HttpClient(new ScriptHandler(request =>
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
                })),
                connection, clock, hub);
            service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
            service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
            rig = new Rig { Service = service, Connection = connection, Clock = clock, Hub = hub };
            return rig;
        }

        public static Rig OverHttp(IFixture fixture, FakeLocalService host)
        {
            var connection = fixture.Create<LocalServiceConnection>();
            var clock = new MilestoneClock(Start);
            var hub = new V2HarvestHub();
            var service = Create(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, connection, clock, hub);
            service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(host.BaseUrl);
            service.EndpointsForTests.Remember(host.BaseUrl, DateTimeOffset.UtcNow);
            return new Rig { Service = service, Connection = connection, Clock = clock, Hub = hub };
        }

        private static LocalLanPlayService Create(HttpClient http, LocalServiceConnection connection, MilestoneClock clock, V2HarvestHub hub)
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
                NullLogger<LocalLanPlayService>.Instance,
                connection: connection,
                mpHub: hub);
            service.Time = clock;
            service.DelayAsync = (_, _) => Task.CompletedTask;
            return service;
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(next(request));
    }

    /// <summary>A LocalService stand-in: a real HTTP server on 127.0.0.1 and a random free port.</summary>
    private sealed class FakeLocalService : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _name;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _postV2;

        private FakeLocalService(string name)
        {
            _name = name;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }

        public int PostV2Count => Volatile.Read(ref _postV2);

        public static FakeLocalService Start(string name) => new(name);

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
