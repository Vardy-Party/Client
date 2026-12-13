using System;
using System.Collections.Concurrent;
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
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VardyParty.Auth;
using VardyParty.Hosting;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// End to end with a local server that behaves like the session-gated playlist host seen on
/// 13 Dec: the master 302s to <c>?cookieCheck=1</c> and sets <c>cookieCheck</c>, the checked request
/// sets <c>hlsSession</c>, and the variant and audio playlists answer 401 JSON without it.
/// The real managed Media client (DI), the shared jar, the seeder and the attach pipeline run;
/// a fake "engine" stands in for Windows <c>AdaptiveMediaSource</c> by fetching the variants with
/// only the cookies it was given. NOT covered here: <c>AdaptiveMediaSource</c> itself and the WinRT
/// cookie manager (Windows-only, not available in CI).
/// </summary>
public class PlaybackMediaClientSessionGateTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (IHttpClientFactory Factory, PlaybackCookieJar Jar, ServiceProvider Provider) Build(TimeSpan? handlerLifetime = null, RequestCounter? counter = null)
    {
        var services = new ServiceCollection();
        services.AddVardyPartyHttpClients();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        if (handlerLifetime is { } lifetime)
            services.AddHttpClient(PlaybackHttpClients.Media).SetHandlerLifetime(lifetime);
        if (counter is not null)
            services.AddHttpClient(PlaybackHttpClients.Media).AddHttpMessageHandler(() => new CountingHandler(counter));
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IHttpClientFactory>(), provider.GetRequiredService<PlaybackCookieJar>(), provider);
    }

    private sealed class RequestCounter
    {
        public int Count;
    }

    private sealed class CountingHandler(RequestCounter counter) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref counter.Count);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>What the engine would send: only the cookies it was seeded with.</summary>
    private sealed class FakeEngineStore : IPlaylistCookieStore
    {
        public ConcurrentDictionary<string, string> Cookies { get; } = new();

        public void Set(PlaybackCookieSeed seed) => Cookies[seed.Name] = seed.Value;

        public string Header => string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}"));
    }

    private static async Task<HttpStatusCode> EngineFetchAsync(Uri uri, FakeEngineStore store)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (store.Cookies.Count > 0)
            request.Headers.TryAddWithoutValidation("Cookie", store.Header);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static Uri Master(SessionGateServer server) => new($"{server.BaseUri}live/oak/index.m3u8");

    [Fact]
    public async Task MediaClient_FollowsTheCookieCheckRedirect_AndTheSharedJarHoldsBothCookies()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, jar, provider) = Build();
        using var _ = provider;

        // Act
        using var response = await factory.CreateClient(PlaybackHttpClients.Media).GetAsync(Master(server));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("#EXTM3U", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var names = jar.Container.GetCookies(Master(server)).Select(c => c.Name).Order().ToArray();
        Assert.Equal(new[] { "cookieCheck", "hlsSession" }, names);
        Assert.Equal(2, server.MasterRequests);
    }

    [Fact]
    public async Task WithoutSeeding_TheEnginesVariantAndAudioFetchesGet401_TheOldManifestParseFailure()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var engine = new FakeEngineStore();

        // Act
        var variant = await EngineFetchAsync(server.Variant, engine);
        var audio = await EngineFetchAsync(server.Audio, engine);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, variant);
        Assert.Equal(HttpStatusCode.Unauthorized, audio);
    }

    [Fact]
    public async Task AttachPipeline_SeedsTheJarsCookiesIntoTheEngine_SoTheVariantAndAudioFetchesSucceed()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, jar, provider) = Build();
        using var _ = provider;
        var engine = new FakeEngineStore();
        var pipeline = new PlaylistAttachPipeline<string>(
            engine,
            uri => jar.Container.GetCookies(uri).Cast<Cookie>().ToList(),
            TimeSpan.FromSeconds(10));
        var http = factory.CreateClient(PlaybackHttpClients.Media);

        // Act
        var outcome = await pipeline.CreateAsync(
            Master(server),
            null,
            async token => await http.GetByteArrayAsync(Master(server), token),
            async (_, _) =>
            {
                var variant = await EngineFetchAsync(server.Variant, engine);
                var audio = await EngineFetchAsync(server.Audio, engine);
                if (variant != HttpStatusCode.OK || audio != HttpStatusCode.OK)
                    throw new InvalidOperationException("Adaptive source failed: ManifestParseFailure");
                return "source";
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.Contains("hlsSession", engine.Cookies.Keys);
    }

    [Fact]
    public async Task AttachPipeline_WithASeedingStoreThatDropsEverything_FailsLikeTheOldBugDid()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, jar, provider) = Build();
        using var _ = provider;
        var engine = new FakeEngineStore();
        var dropped = _fixture.GetMock<IPlaylistCookieStore>();
        var pipeline = new PlaylistAttachPipeline<string>(
            dropped.Object,
            uri => jar.Container.GetCookies(uri).Cast<Cookie>().ToList(),
            TimeSpan.FromSeconds(10));
        var http = factory.CreateClient(PlaybackHttpClients.Media);

        // Act
        var outcome = await pipeline.CreateAsync(
            Master(server),
            null,
            async token => await http.GetByteArrayAsync(Master(server), token),
            async (_, _) =>
            {
                if (await EngineFetchAsync(server.Variant, engine) != HttpStatusCode.OK)
                    throw new InvalidOperationException("Adaptive source failed: ManifestParseFailure");
                return "source";
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Faulted, outcome.Status);
        Assert.True(PlaybackPolicy.IsManifestCreationFailure(outcome.Error!.Message));
    }

    [Fact]
    public async Task AttachPipeline_WhenTheMasterNeverAnswers_TimesOutInsteadOfWaitingOnTheInfiniteMediaClientTimeout()
    {
        // Arrange
        await using var server = new SessionGateServer { HangMaster = true };
        var (factory, jar, provider) = Build();
        using var _ = provider;
        var pipeline = new PlaylistAttachPipeline<string>(
            new FakeEngineStore(),
            uri => jar.Container.GetCookies(uri).Cast<Cookie>().ToList(),
            TimeSpan.FromMilliseconds(500));
        var http = factory.CreateClient(PlaybackHttpClients.Media);

        // Act
        var outcome = await pipeline.CreateAsync(
            Master(server),
            null,
            async token => await http.GetByteArrayAsync(Master(server), token),
            (_, _) => Task.FromResult("source"),
            CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
    }

    [Fact]
    public async Task SharedJar_SurvivesHandlerRotation_AndTheNewHandlerSendsTheSessionCookie()
    {
        // Arrange — a 1s handler lifetime (the minimum) forces the factory to build a new handler.
        await using var server = new SessionGateServer();
        var (factory, jar, provider) = Build(TimeSpan.FromSeconds(1));
        using var _ = provider;
        using var first = await factory.CreateClient(PlaybackHttpClients.Media).GetAsync(Master(server));
        await Task.Delay(1500);

        // Act
        using var second = await factory.CreateClient(PlaybackHttpClients.Media).GetAsync(server.Variant);

        // Assert
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains(jar.Container.GetCookies(Master(server)).Cast<Cookie>(), c => c.Name == "hlsSession");
    }

    [Fact]
    public async Task SharedJar_IsNotSharedWithTheStreamApiOrProbeClients()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, _, provider) = Build();
        using var _ = provider;
        using var warmed = await factory.CreateClient(PlaybackHttpClients.Media).GetAsync(Master(server));

        // Act
        using var streamApi = await factory.CreateClient("StreamApi").GetAsync(server.Variant);
        using var probe = await factory.CreateClient(PlaybackHttpClients.Probe).GetAsync(server.Variant);

        // Assert — those clients never saw the cookie the Media client was given.
        Assert.Equal(HttpStatusCode.Unauthorized, streamApi.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, probe.StatusCode);
    }

    [Fact]
    public async Task SharedJar_ConcurrentMediaRequests_AllSucceedAndLeaveOneSessionPerCookieName()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, jar, provider) = Build();
        using var _ = provider;
        var http = factory.CreateClient(PlaybackHttpClients.Media);

        // Act
        var statuses = await Task.WhenAll(Enumerable.Range(0, 24).Select(async _ =>
        {
            using var response = await http.GetAsync(Master(server));
            return response.StatusCode;
        }));

        // Assert
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
        var cookies = jar.Container.GetCookies(Master(server)).Cast<Cookie>().ToList();
        Assert.Single(cookies, c => c.Name == "hlsSession");
        Assert.Single(cookies, c => c.Name == "cookieCheck");
    }

    [Fact]
    public void PlaybackCookieJar_IsOneSingleton_NotAPerClientContainer()
    {
        // Arrange
        var (_, jar, provider) = Build();
        using var _ = provider;

        // Act
        var again = provider.GetRequiredService<PlaybackCookieJar>();

        // Assert
        Assert.Same(jar, again);
        Assert.Same(jar.Container, again.Container);
    }

    // ---------- the managed route: the engine's own fetches answered by the managed client ----------

    [Fact]
    public async Task ManagedRoute_VariantAndAudioFetchesSucceedWithoutAnyCookieSeeding()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, _, provider) = Build();
        using var _ = provider;
        var http = factory.CreateClient(PlaybackHttpClients.Media);
        await http.GetByteArrayAsync(Master(server));
        var fetcher = new ManagedPlaylistFetcher(http);

        // Act
        var variant = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Variant, []), CancellationToken.None);
        var audio = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Audio, []), CancellationToken.None);

        // Assert
        Assert.Equal(200, variant.Status);
        Assert.Equal(200, audio.Status);
        Assert.Equal(2, fetcher.Served);
    }

    [Fact]
    public async Task ManagedRoute_EveryRequestTheServerSawWentThroughTheMediaClientPipeline_NoOtherRoad()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var counter = new RequestCounter();
        var (factory, _, provider) = Build(counter: counter);
        using var _ = provider;
        var http = factory.CreateClient(PlaybackHttpClients.Media);
        var fetcher = new ManagedPlaylistFetcher(http);
        var pipeline = new PlaylistAttachPipeline<string>(null, null, TimeSpan.FromSeconds(10));

        // Act
        var outcome = await pipeline.CreateAsync(
            Master(server),
            null,
            async token => await http.GetByteArrayAsync(Master(server), token),
            async (_, token) =>
            {
                var variant = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Variant, []), token);
                var audio = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Audio, []), token);
                return variant.Status == 200 && audio.Status == 200 ? "source" : throw new InvalidOperationException("Adaptive source failed: ManifestParseFailure");
            },
            CancellationToken.None);

        // Assert — the 302 hop adds one request inside the client; the pipeline counts the sends it made.
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.True(counter.Count >= 3);
        Assert.Equal(server.TotalRequests, counter.Count + 1 /* the redirect the client followed inside one send */);
    }

    [Fact]
    public async Task ManagedRoute_WithoutAMasterFetchFirst_ThePlaylistsAnswer401_ThePassThroughNotAnException()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, _, provider) = Build();
        using var _ = provider;
        var fetcher = new ManagedPlaylistFetcher(factory.CreateClient(PlaybackHttpClients.Media));

        // Act
        var answer = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Variant, []), CancellationToken.None);

        // Assert
        Assert.Equal(401, answer.Status);
    }

    [Fact]
    public async Task ManagedRoute_AfterHandlerRotation_TheJarStillAuthenticatesTheEnginesFetches()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, _, provider) = Build(TimeSpan.FromSeconds(1));
        using var _ = provider;
        await factory.CreateClient(PlaybackHttpClients.Media).GetByteArrayAsync(Master(server));
        await Task.Delay(1500);
        var fetcher = new ManagedPlaylistFetcher(factory.CreateClient(PlaybackHttpClients.Media));

        // Act
        var answer = await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Variant, []), CancellationToken.None);

        // Assert
        Assert.Equal(200, answer.Status);
    }

    [Fact]
    public async Task ManagedRoute_WhenTheHostNeverAnswersTheVariants_TheAttachTimesOutInsideItsBudget()
    {
        // Arrange
        await using var server = new SessionGateServer { HangVariants = true };
        var (factory, _, provider) = Build();
        using var _ = provider;
        var http = factory.CreateClient(PlaybackHttpClients.Media);
        var fetcher = new ManagedPlaylistFetcher(http);
        var pipeline = new PlaylistAttachPipeline<string>(null, null, TimeSpan.FromMilliseconds(600), pollInterval: TimeSpan.FromMilliseconds(10));

        // Act
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await pipeline.CreateAsync(
            Master(server),
            null,
            async token => await http.GetByteArrayAsync(Master(server), token),
            async (_, token) =>
            {
                await fetcher.SendAsync(new ManagedFetchRequest("GET", server.Variant, []), token);
                return "source";
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ManagedRoute_ConcurrentEngineFetches_AllAuthenticatedFromTheOneJar()
    {
        // Arrange
        await using var server = new SessionGateServer();
        var (factory, _, provider) = Build();
        using var _ = provider;
        var http = factory.CreateClient(PlaybackHttpClients.Media);
        await http.GetByteArrayAsync(Master(server));
        var fetcher = new ManagedPlaylistFetcher(http);

        // Act
        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(i =>
            fetcher.SendAsync(new ManagedFetchRequest("GET", i % 2 == 0 ? server.Variant : server.Audio, []), CancellationToken.None)));

        // Assert
        Assert.All(answers, a => Assert.Equal(200, a.Status));
    }

    /// <summary>A tiny mediamtx-like host: cookie check, session cookie, gated variant and audio playlists.</summary>
    private sealed class SessionGateServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _masterRequests;
        private int _totalRequests;

        public SessionGateServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }
        public bool HangMaster { get; set; }
        public bool HangVariants { get; set; }
        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public int MasterRequests => Volatile.Read(ref _masterRequests);
        public string BaseUri => $"http://127.0.0.1:{Port}/";
        public Uri Variant => new($"{BaseUri}live/oak/video1_stream.m3u8");
        public Uri Audio => new($"{BaseUri}live/oak/audio2_stream.m3u8");

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                var cookie = string.Empty;
                for (var line = await reader.ReadLineAsync(); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync())
                {
                    if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                        cookie = line["Cookie:".Length..].Trim();
                }

                var path = requestLine?.Split(' ').ElementAtOrDefault(1) ?? "/";
                Interlocked.Increment(ref _totalRequests);
                var hasSession = cookie.Contains("hlsSession=", StringComparison.Ordinal);
                var hasCheck = cookie.Contains("cookieCheck=", StringComparison.Ordinal);
                string response;

                if (path.StartsWith("/live/oak/index.m3u8", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _masterRequests);
                    if (HangMaster)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        return;
                    }

                    if (!path.Contains("cookieCheck=1", StringComparison.Ordinal))
                    {
                        response = Http(302, "Found", "text/plain", "",
                            "Location: /live/oak/index.m3u8?cookieCheck=1",
                            "Set-Cookie: cookieCheck=1; Path=/; HttpOnly");
                    }
                    else if (!hasCheck)
                    {
                        response = Http(400, "Bad Request", "text/plain", "cookies disabled");
                    }
                    else
                    {
                        const string master =
                            "#EXTM3U\n#EXT-X-VERSION:10\n" +
                            "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"a\",DEFAULT=YES,URI=\"audio2_stream.m3u8\"\n" +
                            "#EXT-X-STREAM-INF:BANDWIDTH=1200000,AUDIO=\"audio\"\nvideo1_stream.m3u8\n";
                        response = Http(200, "OK", "application/vnd.apple.mpegurl", master,
                            "Set-Cookie: hlsSession=fictional-session-1; Path=/; HttpOnly");
                    }
                }
                else if (path.EndsWith("video1_stream.m3u8", StringComparison.Ordinal) || path.EndsWith("audio2_stream.m3u8", StringComparison.Ordinal))
                {
                    if (HangVariants)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        return;
                    }

                    response = hasSession
                        ? Http(200, "OK", "application/vnd.apple.mpegurl", "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-ENDLIST\n")
                        : Http(401, "Unauthorized", "application/json", "{\"status\":\"error\",\"error\":\"session not found\"}");
                }
                else
                {
                    response = Http(404, "Not Found", "text/plain", "");
                }

                var bytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            catch
            {
                // A dropped test connection is not under test.
            }
        }

        private static string Http(int code, string reason, string contentType, string body, params string[] extraHeaders)
            => $"HTTP/1.1 {code} {reason}\r\n"
               + string.Concat(extraHeaders.Select(h => h + "\r\n"))
               + $"Content-Type: {contentType}\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _stop.Dispose();
        }
    }
}
