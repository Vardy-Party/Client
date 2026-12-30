using System.Collections.Generic;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#455: the app container hands announced changes to the games and the VPN server follower.</summary>
public sealed class ChangePushCompositionTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async System.Threading.Tasks.Task TheAppContainer_ActsOnAnAnnouncedChange()
    {
        // Arrange
        var games = _fixture.GetMock<IEnrichedGameService>();
        games.Setup(g => g.FetchNowAsync()).Returns(System.Threading.Tasks.Task.CompletedTask);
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
}
