using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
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

/// <summary>Client#455: a version counts as seen only when the answer carrying it is shown.</summary>
public sealed class ChangePushOverlapTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly ConcurrentQueue<TaskCompletionSource<HttpResponseMessage>> _calls = new();
    private readonly ChangeVersions _versions = new();
    private Dictionary<string, List<Game>>? _board;

    [Fact]
    public async Task BusinessRule_AnAnswerDroppedAsOlder_DoesNotCountItsVersionAsSeen()
    {
        // Arrange
        using var games = Games();
        games.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);
        var later = games.FetchNowAsync();
        await Until(() => _calls.Count == 2);
        _calls.Last().SetResult(Answer("League Alpha", header: null));
        await later;

        // Act
        _calls.First().SetResult(Answer("League Beta", "teamAliases=20"));
        await Task.Delay(200);

        // Assert
        Assert.Equal(["League Alpha"], _board!.Keys);
        Assert.Equal(0, _versions.Reported(ChangeVersions.TeamAliases));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)] // an empty catalog
    public async Task AShownAnswer_CountsItsVersionAsSeen(HttpStatusCode status)
    {
        // Arrange
        using var games = Games();
        games.StartBackgroundPolling();
        await Until(() => _calls.Count == 1);

        // Act
        _calls.First().SetResult(Answer("League Alpha", "teamAliases=20", status));

        // Assert
        await Until(() => _versions.Reported(ChangeVersions.TeamAliases) == 20);
    }

    private static HttpResponseMessage Answer(string league, string? header, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent($$"""{"{{league}}":[]}""", Encoding.UTF8, "application/json"),
        };
        if (header is not null)
        {
            response.Headers.Add(ChangeVersions.HeaderName, header);
        }

        return response;
    }

    private EnrichedGameService Games()
    {
        var settings = Options.Create(new GamesApiSettings
        {
            RefreshSchedule = 3600,
            CallTimeoutSeconds = 30,
            M3U8CallTimeoutSeconds = 5,
            MaxRetries = 0
        });
        var api = new ApiService(
            new HttpClient(new Held(_calls)),
            NullLogger<ApiService>.Instance,
            _fixture.GetMock<ILocalLanPlayService>().Object,
            settings,
            Options.Create(_fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://api.example.test").Create()));
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var games = new EnrichedGameService(
            api,
            bbc.Object,
            _fixture.GetMock<IGameMatcher>().Object,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, MaxRetries = 0 }),
            settings,
            NullLogger<EnrichedGameService>.Instance,
            initialEnrichmentValve: TimeSpan.Zero,
            versions: _versions);
        games.GamesStream.Subscribe(board => _board = board);
        return games;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }

    private sealed class Held(ConcurrentQueue<TaskCompletionSource<HttpResponseMessage>> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = new TaskCompletionSource<HttpResponseMessage>();
            calls.Enqueue(call);
            return call.Task;
        }
    }
}
