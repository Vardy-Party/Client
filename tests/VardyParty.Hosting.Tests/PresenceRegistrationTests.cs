using System;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

public sealed class PresenceRegistrationTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async System.Threading.Tasks.Task AHead_CanResolvePresence_AndTheNicknameCalls()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<APISettings>(o => o.HeadlessBaseUrl = "https://api.example.com");
        services.AddSingleton(_fixture.Create<IAuthTokenProvider>());
        services.AddSingleton(_fixture.Create<INativeVideoPlayerService>());
        services.AddSingleton<SelectionState>();
        services.AddVardyPartyHttpClients();
        await using var provider = services.BuildServiceProvider();

        // Act
        var runtime = provider.GetRequiredService<IPresenceRuntime>();
        var nicknames = provider.GetRequiredService<INicknameService>();

        // Assert
        Assert.IsType<PresenceRuntime>(runtime);
        Assert.IsType<NicknameService>(nicknames);
    }
}
