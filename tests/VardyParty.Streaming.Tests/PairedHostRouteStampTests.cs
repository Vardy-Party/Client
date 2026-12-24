using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.LocalService.Abstractions;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Client#189: an answer from the paired compute host is stamped with the route it was asked under.</summary>
public sealed class PairedHostRouteStampTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APairedHostAnswer_CarriesTheRouteItWasAskedUnder(bool wantsVpn)
    {
        // Arrange - no LocalService on the network, a paired compute host that answers.
        var remote = _fixture.GetMock<IRemoteComputePlay>();
        remote.SetupGet(r => r.IsPaired).Returns(true);
        remote.Setup(r => r.ResolveAsync(It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new M3U8Response { Url = "https://cdn.example.com/live/a.m3u8" });
        var sut = new LocalLanPlayService(
            new HttpClient(),
            Options.Create(new GamesApiSettings { CallTimeoutSeconds = 5, MaxRetries = 0, RefreshSchedule = 60, M3U8CallTimeoutSeconds = 5 }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            remoteCompute: remote.Object,
            connection: new LocalServiceConnection { WantsVpn = wantsVpn })
        {
            DiscoverOverrideForTests = _ => Task.FromResult<string?>(null),
        };

        // Act
        var response = await sut.ResolveM3U8UrlAsync("https://streams.example.com/match");

        // Assert
        Assert.Equal(wantsVpn, response!.ResolvedUnderVpn);
    }
}