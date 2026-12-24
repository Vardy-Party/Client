using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

public class LocalServiceEndpointPolicyTests
{
    private static readonly string Pinned = new('a', 64);
    private static readonly string Other = new('b', 64);

    private static (LocalServiceTrust Trust, InMemoryLocalServiceTrustStore Store) NewTrust(string? pinned = null)
    {
        var store = new InMemoryLocalServiceTrustStore();
        if (pinned is not null)
        {
            store.Save(new LocalServicePin(pinned, "box", DateTimeOffset.UnixEpoch));
        }

        return (new LocalServiceTrust(store), store);
    }

    private static Task<string?> Presents(string? sha) => Task.FromResult(sha);

    private static Task<string?> ChooseAsync(
        ILocalServiceTrust? trust,
        int httpsPort,
        string? presented,
        string? advertised = null,
        int httpPort = 5019) =>
        LocalServiceEndpointPolicy.ChooseAsync(
            "192.168.1.20",
            httpPort,
            httpsPort,
            advertised,
            "box",
            trust,
            (_, _, _) => Presents(presented),
            NullLogger.Instance,
            CancellationToken.None);

    [Fact]
    public async Task FirstContact_OverHttps_PinsTheCertificate_AndUsesHttps()
    {
        // Arrange
        var (trust, store) = NewTrust();

        // Act
        var url = await ChooseAsync(trust, 5020, Pinned, advertised: Pinned);

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
        Assert.Equal(Pinned, store.Load()?.Sha256);
    }

    [Fact]
    public async Task FirstContact_WhenTheCertificateIsNotTheOneAnnounced_PinsNothing()
    {
        // Arrange
        var (trust, store) = NewTrust();

        // Act
        var url = await ChooseAsync(trust, 5020, presented: Other, advertised: Pinned);

        // Assert
        Assert.Null(url);
        Assert.False(trust.IsPinned);
        Assert.Null(store.Load());
        Assert.NotNull(trust.LastRefusal);
    }

    [Fact]
    public async Task FirstContact_WithoutAnAnnouncedFingerprint_StillPins()
    {
        // Arrange
        var (trust, _) = NewTrust();

        // Act
        var url = await ChooseAsync(trust, 5020, Pinned);

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
    }

    [Fact]
    public async Task Pinned_WhenTheServicePresentsThePin_UsesHttps()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        trust.NoteRefusal("stale");

        // Act
        var url = await ChooseAsync(trust, 5020, Pinned, advertised: Other);

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.True(trust.Remembers("192.168.1.20"));
        Assert.Null(trust.LastRefusal);
    }

    [Fact]
    public async Task Pinned_WhenTheCertificateChanged_IsRefused_AndThePinDoesNotMove()
    {
        // Arrange
        var (trust, store) = NewTrust(Pinned);

        // Act
        var url = await ChooseAsync(trust, 5020, Other, advertised: Other);

        // Assert
        Assert.Null(url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
        Assert.Equal(Pinned, store.Load()?.Sha256);
        Assert.Contains("changed", trust.LastRefusal, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Pinned_WhenTheServiceOffersOnlyPlainHttp_IsRefused_NoDowngrade()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);

        // Act
        var url = await ChooseAsync(trust, httpsPort: 0, presented: null);

        // Assert
        Assert.Null(url);
        Assert.Equal(LocalServiceTls.HttpOnlyMessage, trust.LastRefusal);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Unpinned_WhenTheServiceOffersOnlyPlainHttp_IsIgnored_AndPinsNothing()
    {
        // Arrange
        var (trust, _) = NewTrust();

        // Act
        var url = await ChooseAsync(trust, httpsPort: 0, presented: null, httpPort: 5137);

        // Assert
        Assert.Null(url);
        Assert.False(trust.IsPinned);
        Assert.Equal(LocalServiceTls.HttpOnlyMessage, trust.LastRefusal);
    }

    [Fact]
    public async Task Unpinned_WhenHttpOnlyArrivesFirst_ThenHttps_ChoosesHttpsAndPins()
    {
        // Arrange
        var (trust, _) = NewTrust();

        // Act
        var first = await ChooseAsync(trust, httpsPort: 0, presented: null);
        var second = await ChooseAsync(trust, 5020, Pinned);

        // Assert
        Assert.Null(first);
        Assert.Equal("https://192.168.1.20:5020", second);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
        Assert.Null(trust.LastRefusal);
    }

    [Fact]
    public async Task WhenTheTlsHandshakeFails_TheResponderIsIgnored()
    {
        // Arrange
        var (trust, _) = NewTrust();

        // Act
        var url = await ChooseAsync(trust, 5020, presented: null);

        // Assert
        Assert.Null(url);
        Assert.False(trust.IsPinned);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task WithoutATrustService_StillDoesNotUsePlainHttp()
    {
        // Arrange
        // Act
        var https = await ChooseAsync(trust: null, httpsPort: 5020, presented: Pinned);
        var httpOnly = await ChooseAsync(trust: null, httpsPort: 0, presented: null);

        // Assert
        Assert.Equal("https://192.168.1.20:5020", https);
        Assert.Null(httpOnly);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Resolve_WhenACleartextEndpointWasCachedBeforeThePin_RediscoversAndNeverReturnsHttp()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("http://192.168.1.20:5019", DateTimeOffset.UtcNow);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>("https://192.168.1.20:5020");

        // Act
        var url = await service.GetServiceBaseUrlAsync();

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
    }

    [Fact]
    public async Task Resolve_WhenOnlyCleartextIsOffered_AfterAPin_ReturnsNull()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>("http://192.168.1.20:5019");

        // Act
        var url = await service.GetServiceBaseUrlAsync();

        // Assert
        Assert.Null(url);
    }

    [Fact]
    [Trait("Protocol", "CLI-SEC-01")]
    public async Task Resolve_WhenOnlyCleartextIsOffered_BeforeAPin_ReturnsNull()
    {
        // Arrange
        var (trust, _) = NewTrust();
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>("http://192.168.1.20:5019");

        // Act
        var url = await service.GetServiceBaseUrlAsync();

        // Assert
        Assert.Null(url);
        Assert.False(trust.IsPinned);
        Assert.Equal(LocalServiceTls.HttpOnlyMessage, trust.LastRefusal);
    }

    [Fact]
    public async Task Resolve_AfterTheUserResetsTrust_LearnsTheEndpointAfresh()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("https://192.168.1.20:5020", DateTimeOffset.UtcNow);
        var discoveries = 0;
        service.DiscoverOverrideForTests = _ =>
        {
            Interlocked.Increment(ref discoveries);
            return Task.FromResult<string?>("https://192.168.1.20:5020");
        };

        // Act
        trust.Reset();
        var url = await service.GetServiceBaseUrlAsync();

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.True(discoveries >= 1);
    }

    [Fact]
    public async Task Rediscover_ForgetsTheLearnedEndpoint_AndNeverReturnsTheStaleOne()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("https://192.168.1.20:5020", DateTimeOffset.UtcNow);
        var discoveries = 0;
        service.DiscoverOverrideForTests = _ =>
        {
            Interlocked.Increment(ref discoveries);
            return Task.FromResult<string?>("https://192.168.1.21:5020");
        };

        // Act
        var url = await service.RediscoverAsync();

        // Assert
        Assert.Equal("https://192.168.1.21:5020", url);
        Assert.Equal(1, discoveries);
        Assert.Equal("https://192.168.1.21:5020", service.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task Rediscover_WhenNothingAnswers_ReturnsNullAfterTheBoundedRetries_AndKeepsNoStaleEndpoint()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        var delays = new System.Collections.Generic.List<TimeSpan>();
        service.DelayAsync = (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        };
        service.EndpointsForTests.Remember("https://192.168.1.20:5020", DateTimeOffset.UtcNow);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);

        // Act
        var url = await service.RediscoverAsync();

        // Assert
        Assert.Null(url);
        Assert.Equal(LocalLanPlayService.DiscoveryRetryDelays, delays);
        Assert.Null(service.EndpointsForTests.LastGood);
    }

    [Fact]
    public async Task Rediscover_WhenTheCallerCancels_Throws()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        service.DiscoverOverrideForTests = token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(null);
        };

        // Act
        var exception = await Record.ExceptionAsync(() => service.RediscoverAsync(cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    [Fact]
    public async Task Rediscover_AfterAReset_PinsTheFirstLocalServiceThatAnswers_DuringTheSearchItself()
    {
        // Arrange - rediscovery is the ordinary endpoint policy: trust on first use, now rather than at the next request.
        var (trust, store) = NewTrust(Pinned);
        trust.Reset();
        var announcements = new StaticLocalServiceAnnouncementSource();
        announcements.Set(Announce("192.168.1.20", 5020, Other));
        var service = NewAnnouncedService(trust, announcements);
        service.ProbeCertificate = (_, _, _) => Presents(Other);

        // Act
        var url = await service.RediscoverAsync();

        // Assert
        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.Equal(Other, trust.Pin?.Sha256);
        Assert.Equal(Other, store.Load()?.Sha256);
    }

    [Theory]
    [InlineData("nothing-answers")]
    [InlineData("plain-http-only")]
    [InlineData("certificate-not-the-one-announced")]
    [InlineData("no-tls-handshake")]
    public async Task Rediscover_AfterAReset_WhenTheReplyIsAbsentOrRefused_PinsNothing(string reply)
    {
        // Arrange
        var (trust, store) = NewTrust(Pinned);
        trust.Reset();
        var announcements = new StaticLocalServiceAnnouncementSource();
        LocalServiceAnnouncement[] replies = reply switch
        {
            "nothing-answers" => Array.Empty<LocalServiceAnnouncement>(),
            "plain-http-only" => new[] { Announce("192.168.1.20", 0, Pinned) },
            _ => new[] { Announce("192.168.1.20", 5020, Pinned) },
        };
        announcements.Set(replies);
        var service = NewAnnouncedService(trust, announcements);
        service.ProbeCertificate = (_, _, _) => Presents(reply switch
        {
            "certificate-not-the-one-announced" => Other,
            "no-tls-handshake" => null,
            _ => Pinned,
        });
        service.DelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var url = await service.RediscoverAsync();

        // Assert
        Assert.Null(url);
        Assert.False(trust.IsPinned);
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task ARefusedCertificate_IsWarnedAboutOnce_NotOnEveryReply()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var logger = new LevelLogger();

        // Act
        for (var reply = 0; reply < 3; reply++)
        {
            await LocalServiceEndpointPolicy.ChooseAsync(
                "192.0.2.20", 5019, 5020, Other, "box", trust, (_, _, _) => Presents(Other), logger, CancellationToken.None);
        }

        // Assert
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Debug));
        Assert.Equal(Pinned, trust.Pin?.Sha256);
    }

    [Fact]
    public async Task ARefusalAfterTheHostWasAcceptedAgain_IsWarnedAboutAgain()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var logger = new LevelLogger();
        Task<string?> Reply(string presented) => LocalServiceEndpointPolicy.ChooseAsync(
            "192.0.2.20", 5019, 5020, null, "box", trust, (_, _, _) => Presents(presented), logger, CancellationToken.None);

        // Act
        await Reply(Other);
        await Reply(Pinned);
        await Reply(Other);

        // Assert
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task AMissingService_IsLoggedOnce_UntilItIsFoundAndLostAgain()
    {
        // Arrange
        var (trust, _) = NewTrust(Pinned);
        var logger = new LevelLogger();
        var service = NewService(trust, logger);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        string? answer = null;
        service.DiscoverOverrideForTests = _ => Task.FromResult(answer);
        int Said() => logger.Entries.Count(e => e.Level >= LogLevel.Information && e.Message.Contains("found no local service"));

        // Act
        await service.RediscoverAsync();
        var first = Said();
        await service.RediscoverAsync();
        var repeated = Said();
        answer = "https://192.0.2.20:5020";
        await service.RediscoverAsync();
        answer = null;
        await service.RediscoverAsync();

        // Assert
        Assert.True(first > 0);
        Assert.Equal(first, repeated);
        Assert.Equal(first * 2, Said());
    }

    private sealed class LevelLogger : ILogger<LocalLanPlayService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static LocalServiceAnnouncement Announce(string host, int httpsPort, string sha) =>
        new(host, $$"""
            {"type":"{{VardyParty.LocalService.Client.Discovery.DiscoveryProtocol.ResponseType}}","httpPort":5019,"httpsPort":{{httpsPort}},"certSha256":"{{sha}}","instanceId":"box","capabilities":["play.stream"],"version":"1.2.0"}
            """);

    private static LocalLanPlayService NewAnnouncedService(ILocalServiceTrust trust, ILocalServiceAnnouncementSource announcements) =>
        new(
            new HttpClient(),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance,
            localServiceTrust: trust,
            announcements: announcements);

    private static LocalLanPlayService NewService(ILocalServiceTrust trust, ILogger<LocalLanPlayService>? logger = null) =>
        new(
            new HttpClient(),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            logger ?? NullLogger<LocalLanPlayService>.Instance,
            localServiceTrust: trust);
}
