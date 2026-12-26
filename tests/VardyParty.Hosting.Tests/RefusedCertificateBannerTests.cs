using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#365: a local-service whose certificate was refused is running, so the home banner names the refusal
/// and the Menu reset instead of asking whether the service is running.
/// </summary>
public sealed class RefusedCertificateBannerTests
{
    private static readonly string Pinned = new('a', 64);
    private static readonly string Other = new('b', 64);
    private const string ResetHint = "Menu > Reset trusted local-service.";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void RefusalBanner_WhenACertificateIsPinned_NamesTheReset()
    {
        // Arrange
        var trust = Trust();
        trust.Trust(Pinned, null);
        var reason = _fixture.Create<string>();
        trust.NoteRefusal(reason);

        // Act
        var banner = trust.RefusalBanner();

        // Assert
        Assert.Equal($"{reason} {ResetHint}", banner);
    }

    [Fact]
    public void RefusalBanner_WhenNothingIsPinned_DoesNotNameAResetThatIsNotThere()
    {
        // Arrange
        var trust = Trust();
        var reason = _fixture.Create<string>();
        trust.NoteRefusal(reason);

        // Act
        var banner = trust.RefusalBanner();

        // Assert
        Assert.Equal(reason, banner);
    }

    [Fact]
    public void Plan_WhenNothingWasRefused_StillAsksWhetherTheServiceIsRunning()
    {
        // Arrange
        var outcome = new StreamResolutionOutcome { LocalServiceUnavailable = true, LocalServiceRefusal = Trust().RefusalBanner() };

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.Equal(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, plan.ErrorMessage);
    }

    [Theory]
    [InlineData(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, "refused", true)]
    [InlineData(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, false)]
    [InlineData(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, null, true)]
    [InlineData(StreamResolutionOutcomeUx.NoHealthyStreamsMessage, "refused", false)]
    public void ClearsOnWarning_TakesDownOnlyALineTheWarningReplaces(string error, string? warning, bool expected)
    {
        // Arrange
        // (the error line and the new warning are the case data)

        // Act
        var clears = StreamResolutionOutcomeUx.ClearsOnWarning(error, warning);

        // Assert
        Assert.Equal(expected, clears);
    }

    /// <summary>Business rule: telling the viewer about a refusal never re-trusts the new certificate.</summary>
    [Fact]
    public async Task APickAfterARefusal_KeepsTheTrustedCertificate()
    {
        // Arrange
        var trust = Trust();
        trust.Trust(Pinned, null);
        await ChooseAsync(trust, Other);

        // Act
        await PickAsync(trust);
        var chosenAgain = await ChooseAsync(trust, Other);

        // Assert
        Assert.Null(chosenAgain);
        Assert.Equal(Pinned, trust.Pin!.Sha256);
    }

    /// <summary>End to end: discovery refuses the certificate, the real search fails, the banner says why.</summary>
    [Fact]
    public async Task ARefusedCertificate_ReachesTheBannerOfAFailedPick()
    {
        // Arrange
        var trust = Trust();
        trust.Trust(Pinned, null);
        await ChooseAsync(trust, Other);

        // Act
        var banner = StreamResolutionOutcomeUx.Plan(await PickAsync(trust)).ErrorMessage;

        // Assert
        Assert.NotNull(banner);
        Assert.Contains("certificate changed", banner, StringComparison.Ordinal);
        Assert.EndsWith(ResetHint, banner, StringComparison.Ordinal);
        Assert.DoesNotContain("Ensure VardyParty Local Service is running", banner, StringComparison.Ordinal);
        Assert.True(StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(banner));
    }

    private static LocalServiceTrust Trust() => new(new InMemoryLocalServiceTrustStore());

    private static Task<string?> ChooseAsync(ILocalServiceTrust trust, string presented) =>
        LocalServiceEndpointPolicy.ChooseAsync(
            "192.168.55.20", 5019, 5020, null, null, trust,
            (_, _, _) => Task.FromResult<string?>(presented),
            NullLogger.Instance,
            CancellationToken.None);

    private async Task<StreamResolutionOutcome> PickAsync(ILocalServiceTrust trust)
    {
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.SetupGet(l => l.UsesRemoteCompute).Returns(false);
        play.Setup(l => l.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _fixture.Inject(trust);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        return await sut.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
    }
}
