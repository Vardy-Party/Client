using Moq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VardyParty.Kernel;
using Xunit;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http;
using System.Text.Json;
using AutoFixture;
using Microsoft.Extensions.Options;
using VardyParty.Streaming;
using VardyParty.TestSupport;

namespace VardyParty.Streaming.Tests
{
    public class ApiServiceTests
    {
        private readonly IFixture _fixture = AutoMoqFixture.Create();

        [Fact]
        public void NormalizeGames_UnspecifiedKind_IsStampedAsUtcWithoutShifting()
        {
            // Arrange: the API wire format is UTC, so an Unspecified kind must be
            // re-stamped, never run through ToUniversalTime (device offset).
            var wireTicks = new DateTime(2026, 8, 26, 14, 0, 0, DateTimeKind.Unspecified);
            var game = _fixture.Build<Game>().With(g => g.Start, wireTicks).Create();
            var dict = new Dictionary<string, List<Game>> { { "League Alpha", [game] } };

            // Act
            ApiService.NormalizeGames(dict);

            // Assert
            Assert.Equal(DateTimeKind.Utc, game.Start.Kind);
            Assert.Equal(wireTicks.Ticks, game.Start.Ticks);
        }

        [Fact]
        public void NormalizeGames_UtcKind_IsUnchanged()
        {
            // Arrange
            var startUtc = new DateTime(2026, 8, 26, 14, 0, 0, DateTimeKind.Utc);
            var game = _fixture.Build<Game>().With(g => g.Start, startUtc).Create();
            var dict = new Dictionary<string, List<Game>> { { "League Alpha", [game] } };

            // Act
            ApiService.NormalizeGames(dict);

            // Assert
            Assert.Equal(startUtc, game.Start);
            Assert.Equal(DateTimeKind.Utc, game.Start.Kind);
        }

        [Fact]
        public void NormalizeGames_LocalKind_IsConvertedToUtc()
        {
            // Arrange
            var startLocal = new DateTime(2026, 8, 26, 15, 0, 0, DateTimeKind.Local);
            var game = _fixture.Build<Game>().With(g => g.Start, startLocal).Create();
            var dict = new Dictionary<string, List<Game>> { { "League Alpha", [game] } };

            // Act
            ApiService.NormalizeGames(dict);

            // Assert
            Assert.Equal(DateTimeKind.Utc, game.Start.Kind);
            Assert.Equal(startLocal.ToUniversalTime(), game.Start);
        }

        [Fact]
        public async Task GetAllGamesAsync_SetsLeagueFields()
        {
            // Arrange
            var league = "SomeLeague";
            var game = _fixture.Build<Game>()
                .With(g => g.Home, "H")
                .With(g => g.Away, "A")
                .With(g => g.League, string.Empty)
                .With(g => g.ApiLeague, string.Empty)
                .Create();
            var apiGames = new Dictionary<string, List<Game>> { { league, [game] } };

            var json = JsonSerializer.Serialize(apiGames);
            var handler = new FakeHttpMessageHandler(json);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };

            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 0)
                .Create();

            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var all = await api.GetAllGamesAsync(forceRefresh: true);

            // Assert
            Assert.True(all.ContainsKey(league));
            Assert.Equal(league, all[league][0].League);
            Assert.Equal(league, all[league][0].ApiLeague);
        }

        [Fact]
        public async Task GetStreamsAsync_ReputationWithNonCanonicalCasing_DeserializesWithoutThrowing()
        {
            // Arrange
            const string json = """{"href":"https://streams.example.com/match","streams":[{"url":"https://streams.example.com/1","channel":"Channel North","reputation":"Very good"}]}""";
            var handler = new FakeHttpMessageHandler(json);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var response = await api.GetStreamsAsync("League Alpha", "Home United", "Away City");

            // Assert
            Assert.NotNull(response);
            var stream = Assert.Single(response!.Streams);
            Assert.Equal(StreamReputation.VeryGood, stream.Reputation);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetStreamsAsync_MalformedJsonPayload_FailsFastWithoutRetrying()
        {
            // Arrange
            const string malformedJson = """{"href":"https://streams.example.com/match","streams":42}""";
            var handler = new FakeHttpMessageHandler(malformedJson);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var response = await api.GetStreamsAsync("League Alpha", "Home United", "Away City");

            // Assert
            Assert.Null(response);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public void IApiService_DoesNotExposeGetEnrichedStreamsAsync()
        {
            // Arrange
            var apiSurface = typeof(IApiService);

            // Act
            var removed = apiSurface.GetMethod("GetEnrichedStreamsAsync");

            // Assert
            Assert.Null(removed);
        }

        [Fact]
        public async Task GetAllGamesAsync_EmptyCatalog404_DeliversEmptyBoardWithoutRetrying()
        {
            // Arrange: the API answers 404 when its catalog is empty (late
            // night, all matches finished) — a semantic "no games", never a
            // transient failure worth retrying or surfacing as an error.
            var handler = new FakeHttpMessageHandler(
                """{"error":"No games found"}""", System.Net.HttpStatusCode.NotFound);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var all = await api.GetAllGamesAsync(forceRefresh: true);

            // Assert
            Assert.NotNull(all);
            Assert.Empty(all);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetStreamsAsync_NotFound_ReturnsNullWithoutRetrying()
        {
            // Arrange: a 404 from the per-match streams endpoint means "no
            // streams for this match" — an answer, not a failure to retry.
            var handler = new FakeHttpMessageHandler(
                """{"error":"No games in league"}""", System.Net.HttpStatusCode.NotFound);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var response = await api.GetStreamsAsync("League Alpha", "Home United", "Away City");

            // Assert
            Assert.Null(response);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetStreamsAsync_Forbidden_ReturnsNullWithoutRetrying()
        {
            // Arrange: a 403 Forbidden means missing permission/role — should abort without retry
            var handler = new FakeHttpMessageHandler(
                """{"error":"Forbidden"}""", System.Net.HttpStatusCode.Forbidden);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            var response = await api.GetStreamsAsync("League Alpha", "Home United", "Away City");

            // Assert
            Assert.Null(response);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_Unauthorized401_ThrowsWithoutRetrying()
        {
            // Arrange: 401 Unauthorized from /new catalog endpoint. This must
            // not look like an empty night (404), which the homepage renders
            // as "no games".
            var handler = new FakeHttpMessageHandler(
                """{"error":"Unauthorized"}""", System.Net.HttpStatusCode.Unauthorized);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            await Assert.ThrowsAsync<ApiUnauthorizedException>(() => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_Forbidden403_ThrowsWithoutRetrying()
        {
            // Arrange: 403 Forbidden from /new catalog endpoint. A missing
            // stream-viewer role must not look like an empty night (404).
            var handler = new FakeHttpMessageHandler(
                """{"error":"Forbidden"}""", System.Net.HttpStatusCode.Forbidden);
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, 2)
                .Create();
            var api = new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));

            // Act
            await Assert.ThrowsAsync<ApiForbiddenException>(() => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_NetworkFailure_ThrowsUnreachableInsteadOfAnEmptyBoard()
        {
            // Arrange: nothing answered (connect failure, no HTTP status). An
            // empty dictionary here is what the homepage renders as "no games".
            var handler = new ThrowingHttpMessageHandler(new HttpRequestException("connection failed"));
            var api = CreateGamesApi(handler, maxRetries: 0);

            // Act
            var thrown = await Assert.ThrowsAsync<ApiUnreachableException>(
                () => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.IsType<HttpRequestException>(thrown.InnerException);
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_FailClosedVpnRoute_ThrowsUnreachable()
        {
            // Arrange: with VPN on and no reachable exit the dialer throws an
            // IOException before any request leaves the device.
            var handler = new ThrowingHttpMessageHandler(new System.IO.IOException("VPN tunnel is not connected."));
            var api = CreateGamesApi(handler, maxRetries: 0);

            // Act
            var thrown = await Assert.ThrowsAsync<ApiUnreachableException>(
                () => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.IsType<System.IO.IOException>(thrown.InnerException);
        }

        [Fact]
        public async Task GetAllGamesAsync_NetworkFailure_RetriesBeforeGivingUp()
        {
            // Arrange
            var handler = new ThrowingHttpMessageHandler(new HttpRequestException("connection failed"));
            var api = CreateGamesApi(handler, maxRetries: 1);

            // Act
            await Assert.ThrowsAsync<ApiUnreachableException>(() => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.Equal(2, handler.RequestCount);
        }

        [Theory]
        [InlineData(System.Net.HttpStatusCode.OK, "not json at all")]
        [InlineData(System.Net.HttpStatusCode.OK, "{\"error\":\"busy\"}")]
        [InlineData(System.Net.HttpStatusCode.OK, "")]
        [InlineData(System.Net.HttpStatusCode.OK, "null")]
        [InlineData(System.Net.HttpStatusCode.NoContent, "")]
        [InlineData(System.Net.HttpStatusCode.TooManyRequests, "{}")]
        [InlineData(System.Net.HttpStatusCode.RequestTimeout, "{}")]
        [InlineData(System.Net.HttpStatusCode.NotImplemented, "{}")]
        public async Task GetAllGamesAsync_NoUsableCatalogue_ThrowsBadAnswerInsteadOfAnEmptyBoard(
            System.Net.HttpStatusCode statusCode, string body)
        {
            // Arrange
            var handler = new FakeHttpMessageHandler(body, statusCode);
            var api = CreateGamesApi(handler, maxRetries: 0);

            // Act
            var thrown = await Assert.ThrowsAsync<ApiBadAnswerException>(
                () => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.False(NetworkFailure.IsUnreachable(thrown));
            Assert.Equal(1, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_TooManyRequests_RetriesBeforeGivingUp()
        {
            // Arrange
            var handler = new FakeHttpMessageHandler("{}", System.Net.HttpStatusCode.TooManyRequests);
            var api = CreateGamesApi(handler, maxRetries: 1);

            // Act
            await Assert.ThrowsAsync<ApiBadAnswerException>(() => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.Equal(2, handler.RequestCount);
        }

        [Fact]
        public async Task GetAllGamesAsync_ValidEmptyCatalogue_DeliversAnEmptyBoard()
        {
            // Arrange
            var api = CreateGamesApi(new FakeHttpMessageHandler("{}"), maxRetries: 0);

            // Act
            var all = await api.GetAllGamesAsync(forceRefresh: true);

            // Assert
            Assert.Empty(all);
        }

        [Theory]
        [InlineData(System.Net.HttpStatusCode.InternalServerError)]
        [InlineData(System.Net.HttpStatusCode.BadGateway)]
        [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
        [InlineData(System.Net.HttpStatusCode.GatewayTimeout)]
        public async Task GetAllGamesAsync_ServerOutageStatus_RetriesAndThrowsApiSystemDown(System.Net.HttpStatusCode statusCode)
        {
            // Arrange
            var handler = new FakeHttpMessageHandler("""{"error":"origin failure"}""", statusCode);
            var api = CreateGamesApi(handler, maxRetries: 1);

            // Act
            var thrown = await Assert.ThrowsAsync<ApiSystemDownException>(
                () => api.GetAllGamesAsync(forceRefresh: true));

            // Assert
            Assert.Equal(2, handler.RequestCount);
            Assert.IsType<HttpRequestException>(thrown.InnerException);
        }

        private ApiService CreateGamesApi(HttpMessageHandler handler, int maxRetries)
        {
            var client = new HttpClient(handler) { BaseAddress = new Uri("https://test.local/") };
            var apiSettings = _fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create();
            var gameApiSettings = _fixture.Build<GamesApiSettings>()
                .With(g => g.CallTimeoutSeconds, 10)
                .With(g => g.MaxRetries, maxRetries)
                .Create();
            return new ApiService(
                client,
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(gameApiSettings),
                Options.Create(apiSettings));
        }

        private sealed class ThrowingHttpMessageHandler(Exception failure) : HttpMessageHandler
        {
            public int RequestCount { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                RequestCount++;
                return Task.FromException<HttpResponseMessage>(failure);
            }
        }

        // Business rule (31 Oct 2026): ApiService used to turn every exception into
        // null, so a local-service blip on the first start read as "no playlist",
        // failed the start and reported the stream. Infrastructure now propagates.
        private ApiService CreateLanApi()
            => new(
                new HttpClient(new FakeHttpMessageHandler("{}")),
                NullLogger<ApiService>.Instance,
                _fixture.GetMock<ILocalLanPlayService>().Object,
                Options.Create(_fixture.Create<GamesApiSettings>()),
                Options.Create(_fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://test.local/").Create()));

        private void LanThrows(Exception ex)
            => _fixture.GetMock<ILocalLanPlayService>()
                .Setup(s => s.ResolveM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string?>(), It.IsAny<System.Threading.CancellationToken>()))
                .ThrowsAsync(ex);

        [Theory]
        [InlineData(LocalServiceUnavailableReason.CallTimeout)]
        [InlineData(LocalServiceUnavailableReason.ConnectionFailed)]
        [InlineData(LocalServiceUnavailableReason.ServiceError)]
        [InlineData(LocalServiceUnavailableReason.V2Disabled)]
        [InlineData(LocalServiceUnavailableReason.Unauthorized)]
        public async Task GetM3U8UrlAsync_LocalServiceUnavailable_Propagates(LocalServiceUnavailableReason reason)
        {
            LanThrows(new LocalServiceUnavailableException(reason, "blip"));

            var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
                () => CreateLanApi().GetM3U8UrlAsync("https://streams.example.test/m", null, "v2", "mp"));

            Assert.Equal(reason, ex.Reason);
        }

        [Fact]
        public async Task ResolveM3U8ForPlaybackAsync_LocalServiceUnavailable_Propagates()
        {
            LanThrows(new LocalServiceUnavailableException(LocalServiceUnavailableReason.CallTimeout, "blip"));
            var stream = _fixture.Build<Stream>().With(s => s.Url, "https://streams.example.test/m").Create();

            await Assert.ThrowsAsync<LocalServiceUnavailableException>(
                () => CreateLanApi().ResolveM3U8ForPlaybackAsync(stream, "/league/home/away"));
        }

        [Fact]
        public async Task GetM3U8UrlAsync_OtherFailure_StillNull()
        {
            LanThrows(new InvalidOperationException("parser bug"));

            Assert.Null(await CreateLanApi().GetM3U8UrlAsync("https://streams.example.test/m"));
        }

        private class FakeHttpMessageHandler(
            string responseJson,
            System.Net.HttpStatusCode statusCode = System.Net.HttpStatusCode.OK) : HttpMessageHandler
        {
            public int RequestCount { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                RequestCount++;
                var resp = new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json")
                };
                return Task.FromResult(resp);
            }
        }
    }
}
