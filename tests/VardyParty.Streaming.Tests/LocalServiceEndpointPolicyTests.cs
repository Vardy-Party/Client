using System;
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
        var (trust, store) = NewTrust();

        var url = await ChooseAsync(trust, 5020, Pinned, advertised: Pinned);

        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
        Assert.Equal(Pinned, store.Load()?.Sha256);
    }

    [Fact]
    public async Task FirstContact_WhenTheCertificateIsNotTheOneAnnounced_PinsNothing()
    {
        var (trust, store) = NewTrust();

        var url = await ChooseAsync(trust, 5020, presented: Other, advertised: Pinned);

        Assert.Null(url);
        Assert.False(trust.IsPinned);
        Assert.Null(store.Load());
        Assert.NotNull(trust.LastRefusal);
    }

    [Fact]
    public async Task FirstContact_WithoutAnAnnouncedFingerprint_StillPins()
    {
        var (trust, _) = NewTrust();

        var url = await ChooseAsync(trust, 5020, Pinned);

        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
    }

    [Fact]
    public async Task Pinned_WhenTheServicePresentsThePin_UsesHttps()
    {
        var (trust, _) = NewTrust(Pinned);

        var url = await ChooseAsync(trust, 5020, Pinned, advertised: Other);

        Assert.Equal("https://192.168.1.20:5020", url);
    }

    [Fact]
    public async Task Pinned_WhenTheCertificateChanged_IsRefused_AndThePinDoesNotMove()
    {
        var (trust, store) = NewTrust(Pinned);

        var url = await ChooseAsync(trust, 5020, Other, advertised: Other);

        Assert.Null(url);
        Assert.Equal(Pinned, trust.Pin?.Sha256);
        Assert.Equal(Pinned, store.Load()?.Sha256);
        Assert.Contains("changed", trust.LastRefusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pinned_WhenTheServiceOffersOnlyPlainHttp_IsRefused_NoDowngrade()
    {
        var (trust, _) = NewTrust(Pinned);

        var url = await ChooseAsync(trust, httpsPort: 0, presented: null);

        Assert.Null(url);
        Assert.Contains("plain HTTP", trust.LastRefusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unpinned_WhenTheServicePredatesHttps_UsesPlainHttp()
    {
        var (trust, _) = NewTrust();

        var url = await ChooseAsync(trust, httpsPort: 0, presented: null, httpPort: 5137);

        Assert.Equal("http://192.168.1.20:5137", url);
        Assert.False(trust.IsPinned);
    }

    [Fact]
    public async Task WhenTheTlsHandshakeFails_TheResponderIsIgnored()
    {
        var (trust, _) = NewTrust();

        var url = await ChooseAsync(trust, 5020, presented: null);

        Assert.Null(url);
        Assert.False(trust.IsPinned);
    }

    [Fact]
    public async Task WithoutATrustService_KeepsTheLegacyHttpBehaviour()
    {
        var url = await ChooseAsync(trust: null, httpsPort: 5020, presented: Pinned);

        Assert.Equal("http://192.168.1.20:5019", url);
    }

    [Fact]
    public async Task Resolve_WhenACleartextEndpointWasCachedBeforeThePin_RediscoversAndNeverReturnsHttp()
    {
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("http://192.168.1.20:5019", DateTimeOffset.UtcNow);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>("https://192.168.1.20:5020");

        var url = await service.GetServiceBaseUrlAsync();

        Assert.Equal("https://192.168.1.20:5020", url);
    }

    [Fact]
    public async Task Resolve_WhenOnlyCleartextIsOffered_AfterAPin_ReturnsNull()
    {
        var (trust, _) = NewTrust(Pinned);
        var service = NewService(trust);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>("http://192.168.1.20:5019");

        var url = await service.GetServiceBaseUrlAsync();

        Assert.Null(url);
    }

    [Fact]
    public async Task Resolve_AfterTheUserResetsTrust_LearnsTheEndpointAfresh()
    {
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

        trust.Reset();
        var url = await service.GetServiceBaseUrlAsync();

        Assert.Equal("https://192.168.1.20:5020", url);
        Assert.True(discoveries >= 1);
    }

    private static LocalLanPlayService NewService(ILocalServiceTrust trust) =>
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
            localServiceTrust: trust);
}
