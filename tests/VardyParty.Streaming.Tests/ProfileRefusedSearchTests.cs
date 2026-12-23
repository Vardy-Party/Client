using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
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
/// Client#298: when local-service would not store the VPN profile and refuses every ask, the search ends and
/// says why, instead of asking every page again and then asking the viewer to choose a profile.
/// </summary>
public class ProfileRefusedSearchTests
{
    private const string Reason = "VPN profile can only be stored by the local-service account.";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private int _asks;

    [Fact]
    public void ProfileRefused_GivesTheServicesReasonAndWhatElseToDo()
    {
        // Arrange
        // (constant reason)

        // Act
        var text = VpnRefusalText.ProfileRefused(Reason);

        // Assert
        Assert.Equal(
            "This computer's local service refused the VPN profile: VPN profile can only be stored by the local-service account. Or turn Use VPN off.",
            text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASearchRefusedForNoProfile_SaysWhyTheProfileIsMissing(bool refusedByService)
    {
        // Arrange
        var expected = refusedByService ? VpnRefusalText.ProfileRefused(Reason) : VpnRefusalText.NoProfileText;
        _fixture.GetMock<IVpnCoordinator>()
            .SetupGet(v => v.ProfileRefusalText)
            .Returns(refusedByService ? expected : null);
        var (sut, game) = Arrange();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert
        Assert.True(outcome.VpnRefused);
        Assert.Equal(expected, outcome.VpnRefusalText);
    }

    [Fact]
    public async Task ASearchWhereEveryAskIsRefused_EndsAfterItsRetries_WithoutAskingEveryPageAgain()
    {
        // Arrange
        var (sut, game) = Arrange();

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<IPlaybackLauncher>().Object);

        // Assert — the first pass and the two bounded re-queue passes, no sweep.
        Assert.True(outcome.VpnRefused);
        Assert.Equal(1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length, _asks);
    }

    private (StreamResolutionOrchestrator Sut, Game Game) Arrange()
    {
        var streams = Enumerable.Range(1, 3)
            .Select(n => _fixture.Build<StreamModel>()
                .With(s => s.Url, $"https://streams.example.test/{n}")
                .With(s => s.Channel, $"lshls {n}")
                .Create())
            .ToArray();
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
        var game = _fixture.Build<Game>().With(g => g.IsFinished, false).Create();
        return (sut, game);
    }

    private async IAsyncEnumerable<EnrichedStream> Refused(List<StreamModel> all)
    {
        Interlocked.Increment(ref _asks);
        foreach (var s in all)
        {
            await Task.Yield();
            yield return new EnrichedStream
            {
                Stream = s,
                Status = StreamResolutionStatus.Deferred,
                DeferReason = StreamDeferReason.VpnRefused,
                VpnRefusalText = VpnRefusalText.NoProfileText,
            };
        }
    }
}
