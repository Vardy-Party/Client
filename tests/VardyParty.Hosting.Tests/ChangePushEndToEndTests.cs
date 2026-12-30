using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#455: a "changed" message on a real presence socket, through the real runtime, to the real games
/// service and API client, with the hub read timing out once.
/// </summary>
public sealed class ChangePushEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private int _served;
    private volatile bool _merged;

    [Fact]
    public async Task ASavedAlias_ReachesAnOpenAppsBoard_WithoutWaitingForTheTimer()
    {
        // Arrange
        await using var hub = new FakePresenceServer();
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler());
        var versions = new ChangeVersions();
        var api = new ApiService(
            new HttpClient(new Catalog(this)),
            NullLogger<ApiService>.Instance,
            _fixture.GetMock<ILocalLanPlayService>().Object,
            Options.Create(new GamesApiSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, M3U8CallTimeoutSeconds = 5, MaxRetries = 0 }),
            Options.Create(_fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://api.example.test").Create()));
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var games = new EnrichedGameService(
            api,
            bbc.Object,
            _fixture.GetMock<IGameMatcher>().Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            Options.Create(new GamesApiSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, M3U8CallTimeoutSeconds = 5, MaxRetries = 0 }),
            NullLogger<EnrichedGameService>.Instance,
            versions: versions);
        Dictionary<string, List<Game>>? board = null;
        games.GamesStream.Subscribe(value => board = value);
        using var follower = new CatalogChangeFollower(games, versions);
        using var session = new PresenceSession(
            new StreamHealthDataCollectionPreference(new InMemoryStreamHealthDataCollectionPreferencesStore()));
        var tokens = _fixture.GetMock<IAuthTokenProvider>();
        tokens.Setup(t => t.GetAccessTokenAsync(It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync("pip-token");
        await using var socket = new PresenceSocketClient(
            session,
            tokens.Object,
            (uri, bearer, ct) => PresenceServiceCollectionExtensions.ConnectAsync(invoker, uri, bearer, ct),
            PresenceSocketClient.SocketUri(hub.BaseUrl, Guid.NewGuid()),
            _fixture.Create<ILogger<PresenceSocketClient>>());
        using var runtime = new PresenceRuntime(
            session,
            socket,
            _fixture.GetMock<INativeVideoPlayerService>().Object,
            new SelectionState(),
            NullLogger<PresenceRuntime>.Instance,
            catalog: follower);
        runtime.Start();
        session.SetSignedIn(true);
        games.StartBackgroundPolling();
        await Until(() => board?.ContainsKey("League Alpha") == true);
        await Until(() => hub.Received.Count > 0);

        // Act
        _merged = true;
        hub.Broadcast("""{"t":"changed","versions":{"teamAliases":20}}""");
        await Until(() => board?.ContainsKey("League Beta") == true);
        await Until(() => versions.Reported(ChangeVersions.TeamAliases) == 20);

        // Assert (the first answer after the save had no header, so it was asked again)
        Assert.Equal(3, Volatile.Read(ref _served));
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the change to arrive");
            await Task.Delay(20);
        }
    }

    private sealed class Catalog(ChangePushEndToEndTests test) : HttpMessageHandler
    {
        private int _afterSave;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref test._served);
            var merged = test._merged;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    merged ? """{"League Beta":[]}""" : """{"League Alpha":[]}""", Encoding.UTF8, "application/json"),
            };
            if (merged && Interlocked.Increment(ref _afterSave) > 1)
            {
                response.Headers.Add(ChangeVersions.HeaderName, "teamAliases=20");
            }

            return Task.FromResult(response);
        }
    }
}
