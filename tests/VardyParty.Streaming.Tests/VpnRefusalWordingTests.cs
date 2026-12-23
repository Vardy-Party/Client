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
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.V2;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#261: every refusal LocalService can answer with (its VPN playback gate and egress guard codes)
/// has its own understandable viewer text. "Egress not verified" never reads like "no exit", and a
/// refusal while the exit comes up reads as waiting, never as an instruction to turn Use VPN off.
/// </summary>
public class VpnRefusalWordingTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    // ---------- unit: the table ----------

    [Theory]
    [InlineData("egress-unverified", VpnRefusalText.EgressUnverifiedText)]
    [InlineData("egress-baseline-unavailable", VpnRefusalText.EgressBaselineUnavailableText)]
    [InlineData("egress-network-unknown", VpnRefusalText.EgressNetworkUnknownText)]
    [InlineData("egress-exit-network-unknown", VpnRefusalText.EgressExitNetworkUnknownText)]
    [InlineData("egress-provider-unavailable", VpnRefusalText.EgressProviderUnavailableText)]
    public void Describe_EveryEgressReasonCode_HasItsOwnText(string reason, string expected)
    {
        // Arrange
        // (inline data)

        // Act
        var refusal = VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, reason, "raw detail");

        // Assert
        Assert.NotNull(refusal);
        Assert.Equal(expected, refusal!.Text);
        Assert.Equal(VpnRefusalKind.EgressNotChecked, refusal.Kind);
    }

    [Theory]
    [InlineData("egress-same-address", VpnRefusalText.EgressSameAddressText)]
    [InlineData("egress-same-network", VpnRefusalText.EgressSameNetworkText)]
    [InlineData("egress-not-a-provider-exit", VpnRefusalText.EgressNotAnExitText)]
    public void Describe_ARefusalCode_DecidesTheText_WhateverTheDetailSays(string reason, string expected)
    {
        // Arrange — wording the Client has never seen: only the code can classify it
        var detail = _fixture.Create<string>();

        // Act
        var refusal = VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, reason, detail);

        // Assert
        Assert.Equal(expected, refusal!.Text);
        Assert.Equal(VpnRefusalKind.EgressRefused, refusal.Kind);
    }

    [Theory]
    [InlineData("egress IP through the VPN equals this host's direct IP 192.0.2.9", VpnRefusalText.EgressSameAddressText)]
    [InlineData("egress through the VPN is in this host's own country and network (Testland, AS64500)", VpnRefusalText.EgressSameNetworkText)]
    [InlineData("egress IP is not a VPN exit", VpnRefusalText.EgressNotAnExitText)]
    public void Describe_RefusalWithNoReasonCode_ReadsTheGuardsDetailLine(string detail, string expected)
    {
        // Arrange
        // (inline data)

        // Act
        var refusal = VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, null, detail);

        // Assert
        Assert.Equal(expected, refusal!.Text);
        Assert.Equal(VpnRefusalKind.EgressRefused, refusal.Kind);
    }

    [Fact]
    public void Describe_EgressRefusalWithNothingRecognised_FallsBackToTheGenericEgressText()
    {
        // Arrange
        var detail = _fixture.Create<string>();

        // Act
        var refusal = VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, null, detail);

        // Assert
        Assert.Equal(VpnRefusalText.EgressGenericText, refusal!.Text);
    }

    [Theory]
    [InlineData("vpn exit is offline", VpnRefusalKind.ExitOffline, VpnRefusalText.ExitOfflineText)]
    [InlineData("no vpn profile on this local-service", VpnRefusalKind.NoProfile, VpnRefusalText.NoProfileText)]
    public void Describe_TheGateErrors_KeepTheirOwnText(string error, VpnRefusalKind kind, string text)
    {
        // Arrange
        // (inline data)

        // Act
        var refusal = VpnRefusalText.Describe(error);

        // Assert
        Assert.Equal(kind, refusal!.Kind);
        Assert.Equal(text, refusal.Text);
    }

    [Fact]
    public void Describe_AnythingElse_IsNotAVpnRefusal()
    {
        // Arrange
        var error = _fixture.Create<string>();

        // Act
        var refusal = VpnRefusalText.Describe(error, "egress-unverified", "x");

        // Assert
        Assert.Null(refusal);
    }

    [Fact]
    public void TryParseVpnRefusal_ReadsTheReasonAndDetailFromTheBody()
    {
        // Arrange
        var body = "{\"error\":\"vpn egress not verified\",\"reason\":\"egress-baseline-unavailable\",\"detail\":\"egress-baseline-unavailable: unknown\"}";

        // Act
        var parsed = LocalServicePlayFailure.TryParseVpnRefusal(503, body, out var refusal, out var raw);

        // Assert
        Assert.True(parsed);
        Assert.Equal(VpnRefusalText.EgressBaselineUnavailableText, refusal.Text);
        Assert.Contains("egress-baseline-unavailable", raw, StringComparison.Ordinal);
    }

    // ---------- business rules ----------

    [Fact]
    public void EveryRefusalText_NeverNamesARawCodeOrTheProviderAndIsDistinctPerReason()
    {
        // Arrange
        var reasons = new[]
        {
            VpnRefusalText.EgressUnverifiedReason, VpnRefusalText.EgressBaselineUnavailableReason,
            VpnRefusalText.EgressNetworkUnknownReason, VpnRefusalText.EgressExitNetworkUnknownReason,
            VpnRefusalText.EgressProviderUnavailableReason,
        };

        // Act
        var texts = reasons
            .Select(r => VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, r, null)!.Text)
            .Concat([VpnRefusalText.EgressSameAddressText, VpnRefusalText.EgressSameNetworkText, VpnRefusalText.EgressNotAnExitText,
                     VpnRefusalText.EgressGenericText, VpnRefusalText.ExitOfflineText, VpnRefusalText.NoProfileText])
            .ToList();

        // Assert
        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.All(texts, t =>
        {
            Assert.DoesNotContain("egress-", t, StringComparison.Ordinal);
            Assert.DoesNotContain("mullvad", t, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void EgressNotChecked_NeverBlamesUseVpnAsTheFix_AndExitOfflineNeverTellsTheViewerToTurnItOff()
    {
        // Arrange
        var notChecked = new[]
        {
            VpnRefusalText.EgressUnverifiedText, VpnRefusalText.EgressBaselineUnavailableText,
            VpnRefusalText.EgressNetworkUnknownText, VpnRefusalText.EgressExitNetworkUnknownText,
            VpnRefusalText.EgressProviderUnavailableText, VpnRefusalText.EgressGenericText,
        };

        // Act
        var exitOffline = VpnRefusalText.ExitOfflineText;

        // Assert
        Assert.All(notChecked, t => Assert.DoesNotContain("turn Use VPN off or", t, StringComparison.OrdinalIgnoreCase));
        Assert.All(notChecked, t => Assert.Contains("exit is up", t, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Turn Use VPN off", exitOffline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Waiting", exitOffline, StringComparison.Ordinal);
    }

    // ---------- e2e: service body -> exception -> row -> orchestrator status -> banner ----------

    [Fact]
    public async Task LocalService_Play503EgressNotVerified_CarriesTheEgressTextOnTheException()
    {
        // Arrange
        var service = CreateLan(Json(HttpStatusCode.ServiceUnavailable,
            "{\"error\":\"vpn egress not verified\",\"reason\":\"egress-unverified\",\"detail\":\"egress-unverified: no IP echo came back\"}"));

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
            () => service.ResolveM3U8UrlAsync("https://streams.example.test/match"));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, ex.Reason);
        Assert.Equal(VpnRefusalText.EgressUnverifiedText, ex.VpnRefusal!.Text);
        Assert.DoesNotContain(VpnRefusalText.EgressUnverifiedText, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("egress-same-address", VpnRefusalText.EgressSameAddressText)]
    [InlineData("egress-same-network", VpnRefusalText.EgressSameNetworkText)]
    [InlineData("egress-not-a-provider-exit", VpnRefusalText.EgressNotAnExitText)]
    public async Task LocalService_Play503WithANewRefusalCode_IsARefusalWithItsText(string reason, string expected)
    {
        // Arrange
        var service = CreateLan(Json(HttpStatusCode.ServiceUnavailable,
            $"{{\"error\":\"vpn egress not verified\",\"reason\":\"{reason}\",\"detail\":\"reworded refusal\"}}"));

        // Act
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(
            () => service.ResolveM3U8UrlAsync("https://streams.example.test/match"));

        // Assert
        Assert.Equal(LocalServiceUnavailableReason.VpnRefused, ex.Reason);
        Assert.Equal(VpnRefusalKind.EgressRefused, ex.VpnRefusal!.Kind);
        Assert.Equal(expected, ex.VpnRefusal.Text);
    }

    [Fact]
    public async Task V2Harvest_ErrorEvent503EgressNotVerified_CarriesTheEgressText()
    {
        // Arrange
        var harvest = new V2HarvestSession();

        // Act
        harvest.Apply(new V2PlayEvent { Type = "error", StatusCode = 503, Error = "vpn egress not verified", Reason = "egress-network-unknown" });

        // Assert
        var ex = await Assert.ThrowsAsync<LocalServiceUnavailableException>(() => harvest.WaitForAsync("Chip A", CancellationToken.None));
        Assert.Equal(VpnRefusalText.EgressNetworkUnknownText, ex.VpnRefusal!.Text);
    }

    [Fact]
    public async Task Resolver_EgressRefusal_PutsTheViewerTextOnTheDeferredRow()
    {
        // Arrange
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var stream = CreateStream(1);
        var refusal = VpnRefusalText.Describe(VpnRefusalText.EgressNotVerifiedError, VpnRefusalText.EgressUnverifiedReason, null)!;
        lan.Setup(s => s.ResolveM3U8UrlAsync(stream.Url, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(LocalServicePlayFailure.VpnRefusedFailure(refusal));
        var resolver = _fixture.Create<StreamResolver>();
        resolver.DelayAsync = (_, _) => Task.CompletedTask;

        // Act
        var rows = new List<EnrichedStream>();
        await foreach (var row in resolver.ResolveStreamsIncrementallyAsync([stream]))
            rows.Add(row);

        // Assert
        var only = Assert.Single(rows);
        Assert.Equal(StreamDeferReason.VpnRefused, only.DeferReason);
        Assert.Equal(VpnRefusalText.EgressUnverifiedText, only.VpnRefusalText);
    }

    [Fact]
    public async Task Orchestrator_EveryCandidateRefusedAsEgressNotVerified_SaysSoInStatusAndBanner_NotNoExit()
    {
        // Arrange
        var streams = Enumerable.Range(1, 3).Select(CreateStream).ToArray();
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        lan.SetupGet(s => s.LastRemoteComputeError).Returns((string?)null);
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(streams.Select(s => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, s).Create()).ToList());
        _fixture.Inject<IStreamSwitchingService>(_fixture.Create<StreamSwitchingService>());
        _fixture.GetMock<IStreamResolver>()
            .Setup(r => r.ResolveStreamsIncrementallyAsync(It.IsAny<List<StreamModel>>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<int>?>()))
            .Returns((List<StreamModel> all, int _, CancellationToken _, Action<int>? _) => Refused(all));
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = async (_, ct) => { ct.ThrowIfCancellationRequested(); await Task.Yield(); };
        sut.CdnRecheckDelayAsync = (_, _) => Task.CompletedTask;
        var progress = new List<StreamResolutionProgress>();
        using var sub = sut.ProgressUpdated.Subscribe(p => { lock (progress) progress.Add(p); });
        var game = _fixture.Build<Game>().With(g => g.IsFinished, true).Create();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.True(outcome.VpnRefused);
        Assert.Equal(VpnRefusalText.EgressUnverifiedText, outcome.VpnRefusalText);
        lock (progress)
        {
            Assert.Contains(progress, p => p.Status == VpnRefusalText.EgressUnverifiedText);
            Assert.DoesNotContain(progress, p => p.Status == StreamResolutionOrchestrator.VpnRefusedStatus);
        }
    }

    // ---------- helpers ----------

    private StreamModel CreateStream(int n) =>
        _fixture.Build<StreamModel>().With(s => s.Url, $"https://streams.example.test/{n}").With(s => s.Channel, $"lshls {n}").Create();

    private static async IAsyncEnumerable<EnrichedStream> Refused(List<StreamModel> all)
    {
        foreach (var s in all)
        {
            await Task.Yield();
            yield return new EnrichedStream
            {
                Stream = s,
                Status = StreamResolutionStatus.Deferred,
                DeferReason = StreamDeferReason.VpnRefused,
                VpnRefusalText = VpnRefusalText.EgressUnverifiedText,
                ErrorMessage = "VPN is on but LocalService has no exit (vpn egress not verified (egress-unverified))"
            };
        }
    }

    private static LocalLanPlayService CreateLan(HttpResponseMessage playResponse)
    {
        var service = new LocalLanPlayService(
            new HttpClient(new ScriptHandler((request, _) =>
                request.RequestUri?.AbsolutePath.Contains("/play/", StringComparison.Ordinal) == true
                    ? Task.FromResult(playResponse)
                    : Task.FromResult(Json(HttpStatusCode.OK, "{}")))),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember("http://10.0.0.4:5070", DateTimeOffset.UtcNow);
        return service;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class ScriptHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next(request, cancellationToken);
    }
}
