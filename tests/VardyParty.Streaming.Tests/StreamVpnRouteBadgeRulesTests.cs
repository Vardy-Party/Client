using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Protocol CLI-RB-01..03 (VAR-6): which streams only the VPN made playable. Judged from this
/// device's VPN-off history only, never from a direct probe, and only while VPN is on.
/// </summary>
public class StreamVpnRouteBadgeRulesTests
{
    private const string Match = "league-alpha|home united|away city";
    private const string Page = "https://geo-locked.example/live/1";
    private DateTimeOffset _now = new(2026, 12, 6, 18, 0, 0, TimeSpan.Zero);

    private StreamOutcomeHistory NewHistory() => StreamOutcomeHistory.ForTests(() => _now);

    [Fact]
    [Trait("Protocol", "CLI-RB-01")]
    public void AStreamThatFailedWithVpnOff_AndIsHealthyWithVpnOn_IsMarkedVpnMadePlayable()
    {
        // Arrange — Jon, 6 Dec: VPN off, the page failed; VPN on, it plays.
        var history = NewHistory();
        history.Record(Match, Page, null, "failed", viaVpn: false);
        var sut = new StreamVpnRouteJudge(history, new LocalServiceConnection { WantsVpn = true });

        // Act / Assert
        Assert.True(sut.VpnMadePlayable(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-03")]
    public void WithVpnOff_NoStreamIsEverMarked()
    {
        var history = NewHistory();
        history.Record(Match, Page, null, "failed", viaVpn: false);
        var sut = new StreamVpnRouteJudge(history, new LocalServiceConnection { WantsVpn = false });

        Assert.False(sut.VpnMadePlayable(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-02")]
    public void WithoutAnyVpnOffHistory_TheStreamIsNotMarked_BecauseNothingIsProbedDirect()
    {
        var history = NewHistory();
        history.Record(Match, Page, null, "working", viaVpn: true);
        var sut = new StreamVpnRouteJudge(history, new LocalServiceConnection { WantsVpn = true });

        Assert.False(sut.VpnMadePlayable(Page));
        Assert.False(new StreamVpnRouteJudge(null, new LocalServiceConnection { WantsVpn = true }).VpnMadePlayable(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-02")]
    public void FailuresWithVpnOn_OrOnAnUnknownRoute_NeverCountAsVpnOffHistory()
    {
        var history = NewHistory();
        history.Record(Match, Page, null, "failed", viaVpn: true);
        history.Record(Match, Page, null, "failed", viaVpn: null);

        Assert.False(history.FailedWithoutVpn(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-02")]
    public void ALaterVpnOffSuccess_ClearsIt_AndALaterVpnOffFailureSetsItAgain()
    {
        var history = NewHistory();
        history.Record(Match, Page, null, "failed", viaVpn: false);
        _now += TimeSpan.FromMinutes(5);
        history.Record("other|match|key", "https://geo-locked.example/live/2", null, "working", viaVpn: false);
        Assert.False(history.FailedWithoutVpn(Page));

        _now += TimeSpan.FromMinutes(5);
        history.Record(Match, Page, null, "failed", viaVpn: false);
        Assert.True(history.FailedWithoutVpn(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-02")]
    public void VpnOffHistory_IsPerHost_AndExpiresAfterTheWindow()
    {
        var history = NewHistory();
        history.Record(Match, Page, null, "failed", viaVpn: false);

        Assert.True(history.FailedWithoutVpn("https://www.geo-locked.example/another-page"));
        Assert.False(history.FailedWithoutVpn("https://open.example/live/1"));
        _now += StreamOutcomeHistory.WithoutVpnWindow + TimeSpan.FromMinutes(1);
        Assert.False(history.FailedWithoutVpn(Page));
    }

    [Fact]
    [Trait("Protocol", "CLI-RB-02")]
    public void VpnOffHistory_SurvivesARestart_AndAnOlderFileStillLoads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-route-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "stream-outcomes.tsv");
        try
        {
            StreamOutcomeHistory.ForFile(path).Record(Match, Page, null, "failed", viaVpn: false);
            Assert.True(StreamOutcomeHistory.ForFile(path).FailedWithoutVpn(Page));

            // A file written before route history existed: four columns per host.
            File.WriteAllText(path, "H\told.example\t\t" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "\n");
            var old = StreamOutcomeHistory.ForFile(path);
            Assert.False(old.FailedWithoutVpn("https://old.example/p"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [Trait("Protocol", "CLI-RB-01")]
    [Trait("Protocol", "CLI-RB-03")]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void TheRule_NeedsVpnOn_HealthyNow_AndAVpnOffFailure(bool vpnOn, bool healthy, bool failedWithoutVpn, bool expected)
    {
        Assert.Equal(expected, StreamVpnRouteJudge.VpnMadePlayable(vpnOn, healthy, failedWithoutVpn));
    }

    [Theory]
    [Trait("Protocol", "CLI-RB-02")]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReportHealth_RecordsTheRouteTheVerdictWasTakenOn(bool wantsVpn, bool expectFailedWithoutVpn)
    {
        // Arrange
        var history = new StreamOutcomeHistory();
        var prefs = new InMemoryStreamHealthDataCollectionPreferencesStore();
        prefs.SaveStreamHealthDataCollectionEnabled(false);
        var sut = new StreamHealthService(
            new HttpClient(new FailHandler()),
            Options.Create(new APISettings { HeadlessBaseUrl = "https://api.example.test" }),
            prefs,
            NullLogger<StreamHealthService>.Instance,
            history,
            new LocalServiceConnection { WantsVpn = wantsVpn });

        // Act
        await sut.ReportHealthAsync("league-alpha", "Home United", "Away City",
            new StreamHealthReport { StreamUrl = Page, Status = "failed" });

        // Assert
        Assert.Equal(expectFailedWithoutVpn, history.FailedWithoutVpn(Page));
    }

    private sealed class FailHandler : HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no network in this test: data collection is off");
    }
}
