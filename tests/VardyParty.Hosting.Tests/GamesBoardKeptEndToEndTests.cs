using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#465, through the real HTTP client and the real games service.</summary>
public sealed class GamesBoardKeptEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<string?> _errors = new();
    private volatile Dictionary<string, List<Game>>? _board;

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>busy</html>")]
    [InlineData(HttpStatusCode.OK, "")]
    public async Task BusinessRule_AFetchWithoutACatalogue_LeavesTheBoardOnScreen(HttpStatusCode status, string body)
    {
        // Arrange
        var server = new CatalogueHandler(HttpStatusCode.OK, Catalogue("League Alpha"));
        using var client = new HttpClient(server);
        using var games = await PollingService(client);
        server.Answer(status, body);

        // Act
        await games.FetchNowAsync();

        // Assert
        Assert.Equal(["League Alpha"], _board!.Keys);
        Assert.Equal(GamesServiceBanner.BadAnswer, _errors.Last());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task BusinessRule_OnlyARealEmptyCatalogue_EmptiesTheBoard(HttpStatusCode status, string body)
    {
        // Arrange
        var server = new CatalogueHandler(HttpStatusCode.OK, Catalogue("League Alpha"));
        using var client = new HttpClient(server);
        using var games = await PollingService(client);
        server.Answer(status, body);

        // Act
        await games.FetchNowAsync();

        // Assert
        Assert.Empty(_board!);
        Assert.Null(_errors.Last());
    }

    private async Task<EnrichedGameService> PollingService(HttpClient client)
    {
        var settings = Options.Create(new GamesApiSettings
        {
            RefreshSchedule = 3600,
            CallTimeoutSeconds = 5,
            M3U8CallTimeoutSeconds = 5,
            MaxRetries = 0
        });
        var api = new ApiService(
            client,
            NullLogger<ApiService>.Instance,
            _fixture.GetMock<ILocalLanPlayService>().Object,
            settings,
            Options.Create(new APISettings { HeadlessBaseUrl = "https://api.example.test" }));
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var games = new EnrichedGameService(
            api,
            bbc.Object,
            _fixture.GetMock<IGameMatcher>().Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            settings,
            NullLogger<EnrichedGameService>.Instance);
        games.GamesStream.Subscribe(board => _board = board);
        games.ErrorStream.Subscribe(error => _errors.Enqueue(error));
        games.StartBackgroundPolling();
        for (var attempt = 0; attempt < 250 && _board is null; attempt++)
        {
            await Task.Delay(20);
        }

        Assert.NotNull(_board);
        return games;
    }

    private string Catalogue(string league) =>
        JsonSerializer.Serialize(new Dictionary<string, List<Game>> { [league] = [_fixture.Create<Game>()] });

    private sealed class CatalogueHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        private volatile Tuple<HttpStatusCode, string> _answer = Tuple.Create(status, body);

        public void Answer(HttpStatusCode next, string nextBody) => _answer = Tuple.Create(next, nextBody);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var answer = _answer;
            return Task.FromResult(new HttpResponseMessage(answer.Item1)
            {
                Content = new StringContent(answer.Item2, Encoding.UTF8, "application/json")
            });
        }
    }
}
