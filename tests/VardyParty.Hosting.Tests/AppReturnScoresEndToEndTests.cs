using System;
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

/// <summary>
/// Client#461: coming back to the app while a scores fetch is still unanswered, through the real games service, BBC
/// fixtures service, page parser and matcher.
/// </summary>
public sealed class AppReturnScoresEndToEndTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ReturningWhileAScoresFetchIsUnanswered_ShowsTheNewScores_AndTheOldAnswerDoesNotTakeThemBack()
    {
        // Arrange
        var bbcPages = new BbcPages();
        using var bbcHttp = new HttpClient(bbcPages);
        var bbc = new BbcFixturesService(
            bbcHttp,
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 60, MaxRetries = 0 }),
            NullLogger<BbcFixturesService>.Instance,
            new BbcHtmlParser(NullLogger<BbcHtmlParser>.Instance, _fixture.GetMock<IBbcJsonParser>().Object));
        var api = _fixture.GetMock<IGamesCatalogApi>();
        api.Setup(a => a.GetAllGamesAsync(It.IsAny<bool>()))
            .ReturnsAsync(() => new Dictionary<string, List<Game>>
            {
                ["League Alpha"] =
                [
                    _fixture.Build<Game>()
                        .OmitAutoProperties()
                        .With(g => g.Home, "Alpha Rovers")
                        .With(g => g.Away, "Beta Town")
                        .With(g => g.Start, DateTime.UtcNow.AddHours(-1))
                        .Create()
                ]
            });
        using var games = new EnrichedGameService(
            api.Object,
            bbc,
            new GameMatcher(NullLogger<GameMatcher>.Instance),
            Options.Create(new BbcFixturesSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 60, MaxRetries = 0 }),
            Options.Create(new GamesApiSettings
            {
                RefreshSchedule = 3600,
                CallTimeoutSeconds = 5,
                M3U8CallTimeoutSeconds = 5,
                MaxRetries = 0
            }),
            NullLogger<EnrichedGameService>.Instance);
        Game? shown = null;
        games.GamesStream.Subscribe(board => Volatile.Write(ref shown, board?.Values.SelectMany(g => g).Single()));
        var sut = new AppForegroundRefresh(_fixture.GetMock<ILocalLanServiceAvailabilityMonitor>().Object, games);
        games.StartBackgroundPolling();
        await Until(() => bbcPages.Held > 0);

        // Act
        sut.SetForeground(false);
        bbcPages.Answer(Page(homeScore: 2, minute: 70));
        sut.SetForeground(true);
        await Until(() => Volatile.Read(ref shown)?.HomeScore == 2);
        // Further on than the new answer, so only its age can keep it off the board.
        bbcPages.ReleaseHeld(Page(homeScore: 3, minute: 80));
        await Task.Delay(300);

        // Assert
        Assert.Equal(2, Volatile.Read(ref shown)!.HomeScore);
        Assert.Equal(70, Volatile.Read(ref shown)!.Minute);
    }

    private static string Page(int homeScore, int minute) =>
        "<html><body><h2>League Alpha</h2>"
        + "<div data-event-id=\"s-1\">"
        + "<div class=\"WithInlineFallback-TeamHome\"><span class=\"DesktopValue\">Alpha Rovers</span></div>"
        + "<div class=\"WithInlineFallback-TeamAway\"><span class=\"DesktopValue\">Beta Town</span></div>"
        + $"<div class=\"Scores\"><div class=\"HomeScore\">{homeScore}</div><div class=\"AwayScore\">0</div></div>"
        + $"<div class=\"MatchProgressContainer\"><div class=\"StyledPeriod\">{minute}'</div></div>"
        + "</div></body></html>";

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }

    /// <summary>Holds every page request until <see cref="Answer"/> is given; requests from then on get that page.</summary>
    private sealed class BbcPages : HttpMessageHandler
    {
        private readonly List<TaskCompletionSource<string>> _held = [];
        private string? _page;

        public int Held
        {
            get { lock (_held) return _held.Count; }
        }

        public void Answer(string page)
        {
            lock (_held) _page = page;
        }

        public void ReleaseHeld(string page)
        {
            lock (_held)
            {
                foreach (var request in _held) request.TrySetResult(page);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Task<string> answer;
            lock (_held)
            {
                if (_page is not null)
                {
                    answer = Task.FromResult(_page);
                }
                else
                {
                    var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _held.Add(held);
                    answer = held.Task;
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(await answer.WaitAsync(cancellationToken), Encoding.UTF8, "text/html")
            };
        }
    }
}
