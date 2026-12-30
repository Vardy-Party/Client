using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Client#455: <c>GET /new</c> answers with the change versions it was served with (API#139).</summary>
public sealed class ApiServiceChangeVersionTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}", 20L)]
    [InlineData(HttpStatusCode.NotFound, "", 20L)] // an empty catalog
    public async Task GetAllGames_CarriesTheChangeVersion_OfAnAnswerItCouldUse(HttpStatusCode status, string body, long version)
    {
        // Arrange
        var sut = Service(status, body);

        // Act
        var games = await sut.GetAllGamesAsync(forceRefresh: true);

        // Assert
        Assert.Equal(version, (games as GamesCatalogAnswer)?.Versions.GetValueOrDefault(ChangeVersions.TeamAliases) ?? 0);
    }

    [Theory]
    [InlineData("")] // nothing was served
    [InlineData("not json")]
    public async Task GetAllGames_CarriesNoChangeVersion_WhenThereIsNoAnswerItCouldUse(string body)
    {
        // Arrange
        var sut = Service(HttpStatusCode.OK, body);

        // Act
        var fetch = () => sut.GetAllGamesAsync(forceRefresh: true);

        // Assert (no answer, so no versions to report)
        await Assert.ThrowsAsync<ApiBadAnswerException>(fetch);
    }

    private ApiService Service(HttpStatusCode status, string body) => new(
        new HttpClient(new Handler(status, body)),
        NullLogger<ApiService>.Instance,
        _fixture.GetMock<ILocalLanPlayService>().Object,
        Options.Create(new GamesApiSettings { RefreshSchedule = 3600, CallTimeoutSeconds = 5, M3U8CallTimeoutSeconds = 5, MaxRetries = 0 }),
        Options.Create(_fixture.Build<APISettings>().With(s => s.HeadlessBaseUrl, "https://api.example.test").Create()));

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            response.Headers.Add(ChangeVersions.HeaderName, "teamAliases=20");
            return Task.FromResult(response);
        }
    }
}
