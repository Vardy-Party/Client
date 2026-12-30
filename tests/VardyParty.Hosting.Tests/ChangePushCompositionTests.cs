using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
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

/// <summary>Client#455: the app container hands announced changes to the games and the VPN server follower.</summary>
public sealed class ChangePushCompositionTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task TheAppContainer_ActsOnAnAnnouncedChange()
    {
        // Arrange
        var games = _fixture.GetMock<IEnrichedGameService>();
        games.Setup(g => g.FetchNowAsync()).Returns(Task.CompletedTask);
        var choice = _fixture.GetMock<IVpnServerChoice>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        services.AddSingleton(_fixture.Create<INativeVideoPlayerService>());
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        services.AddSingleton(games.Object);
        services.AddSingleton(choice.Object);
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IPresenceRuntime>().Start();

        // Act
        provider.GetRequiredService<PresenceSession>().Receive(new PresenceChangedMessage(
            new Dictionary<string, long> { [ChangeVersions.LeagueAliases] = 20, [ChangeVersions.VpnBestServer] = 30 }));

        // Assert
        games.Verify(g => g.FetchNowAsync(), Times.Once);
        choice.Verify(c => c.Announced(30), Times.Once);
    }

    [Fact]
    public async Task TheAppContainer_SharesWhatTheRoutesReported()
    {
        // Arrange
        var bbc = _fixture.GetMock<IBbcFixturesService>();
        bbc.Setup(b => b.GetRollingWindowFixturesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<APISettings>(o => o.HeadlessBaseUrl = "https://api.example.test");
        services.Configure<GamesApiSettings>(o =>
        {
            o.RefreshSchedule = 3600;
            o.CallTimeoutSeconds = 5;
            o.MaxRetries = 0;
        });
        services.Configure<BbcFixturesSettings>(o => o.RefreshSchedule = 3600);
        services.AddSingleton(_fixture.GetMock<IAuthTokenProvider>().Object);
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        services.AddSingleton(bbc.Object);
        services.AddHttpClient<ApiService>().ConfigurePrimaryHttpMessageHandler(() => new Versioned());
        await using var provider = services.BuildServiceProvider();
        var games = (EnrichedGameService)provider.GetRequiredService<IEnrichedGameService>();
        var versions = provider.GetRequiredService<ChangeVersions>();

        // Act
        games.StartBackgroundPolling();
        for (var attempt = 0; attempt < 250 && versions.Reported(ChangeVersions.TeamAliases) == 0; attempt++)
        {
            await Task.Delay(20);
        }

        // Assert
        Assert.Equal(20, versions.Reported(ChangeVersions.TeamAliases));
        Assert.Same(versions, ((VpnServerFollower)provider.GetRequiredService<IVpnServerChoice>()).Versions);
    }

    private sealed class Versioned : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.Headers.Add(ChangeVersions.HeaderName, "teamAliases=20");
            return Task.FromResult(response);
        }
    }
}
