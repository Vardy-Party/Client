using System;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.TestSupport;
using VardyParty.Presentation;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>
/// Every terminal stream-resolution outcome must map to an explicit host plan.
/// The field dead-end these lock in against: no-working-streams (and the
/// gate-refused start) left the picked card latched and said nothing, so
/// re-clicks were swallowed until an app restart.
/// </summary>
public class StreamResolutionOutcomeUxTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Plan_UserClosed_ClearsSelectionWithoutBanner()
    {
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { UserClosed = true });

        Assert.True(plan.ClearSelection);
        Assert.Null(plan.ErrorMessage);
    }

    [Fact]
    public void Plan_PlayerUnavailable_ShowsThePlayersOwnMessage()
    {
        // Arrange
        var outcome = _fixture.Build<StreamResolutionOutcome>()
            .With(o => o.PlayerUnavailable, true)
            .With(o => o.PlaybackResult, PlaybackResult.PlayerUnavailable("libvlc did not finish starting within 120s"))
            .Without(o => o.RemoteComputeError)
            .Without(o => o.UserClosed)
            .Create();

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.True(plan.ClearSelection);
        Assert.Contains("libvlc did not finish starting", plan.ErrorMessage);
    }

    [Fact]
    public void Plan_PlayerUnavailableWithoutAMessage_FallsBackToTheGenericBanner()
    {
        // Arrange
        var outcome = _fixture.Build<StreamResolutionOutcome>()
            .With(o => o.PlayerUnavailable, true)
            .Without(o => o.PlaybackResult)
            .Without(o => o.RemoteComputeError)
            .Without(o => o.UserClosed)
            .Create();

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.PlayerUnavailableMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_SlowLocalService_DoesNotSayUnavailable()
    {
        // Arrange
        var outcome = new StreamResolutionOutcome { LocalServiceSlow = true };

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.Equal(StreamResolutionOutcomeUx.LocalServiceSlowMessage, plan.ErrorMessage);
        Assert.DoesNotContain("unavailable", plan.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_NoWorkingStreams_ClearsSelectionAndSaysSo()
    {
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { NoWorkingStreams = true });

        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.NoHealthyStreamsMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_RemoteComputeError_ShowsComponentReasonAndCorrelationId()
    {
        const string message = "This phone failed: Could not resolve cdn.example. Correlation id: abc123def456";
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { RemoteComputeError = message });

        Assert.True(plan.ClearSelection);
        Assert.Equal(message, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_LocalServiceUnavailable_ClearsSelectionAndSaysLocalServiceUnavailable()
    {
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { LocalServiceUnavailable = true });

        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_VpnRefused_SaysVpnHasNoExitYet_NotThatTheLocalServiceIsDown()
    {
        // Arrange
        var outcome = new StreamResolutionOutcome { VpnRefused = true };

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.VpnNoExitMessage, plan.ErrorMessage);
        Assert.NotEqual(StreamResolutionOutcomeUx.LocalServiceUnavailableMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_VpnRefusedWithAServiceText_ShowsThatTextNotTheNoExitText()
    {
        // Arrange
        var outcome = new StreamResolutionOutcome { VpnRefused = true, VpnRefusalText = VpnRefusalText.EgressUnverifiedText };

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.True(plan.ClearSelection);
        Assert.Equal(VpnRefusalText.EgressUnverifiedText, plan.ErrorMessage);
        Assert.NotEqual(StreamResolutionOutcomeUx.VpnNoExitMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_VpnRefusedWithoutAText_WaitsForTheExitInsteadOfTellingTheViewerToTurnVpnOff()
    {
        // Arrange
        var outcome = new StreamResolutionOutcome { VpnRefused = true };

        // Act
        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        // Assert
        Assert.Equal(VpnRefusalText.ExitOfflineText, plan.ErrorMessage);
        Assert.DoesNotContain("Turn Use VPN off", plan.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_StartRefused_ClearsSelectionAndSaysResolverBusy()
    {
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { StartRefused = true });

        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.ResolverBusyMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_FailedPlaybackWithMessage_SurfacesThatMessage()
    {
        var outcome = new StreamResolutionOutcome
        {
            PlaybackResult = PlaybackResult.Completed("Decoder gave up")
        };

        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        Assert.True(plan.ClearSelection);
        Assert.Equal("Decoder gave up", plan.ErrorMessage);
    }

    [Fact]
    public void Plan_FailedPlaybackWithoutMessage_FallsBackToStreamUnavailable()
    {
        var outcome = new StreamResolutionOutcome
        {
            PlaybackResult = PlaybackResult.Completed(string.Empty)
        };

        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        Assert.True(plan.ClearSelection);
        Assert.Equal(StreamResolutionOutcomeUx.StreamUnavailableMessage, plan.ErrorMessage);
    }

    [Fact]
    public void Plan_SuccessfulSession_LeavesSelectionToResumeDecision()
    {
        var outcome = new StreamResolutionOutcome
        {
            PlaybackResult = PlaybackResult.SuccessResult("Playback finished")
        };

        var plan = StreamResolutionOutcomeUx.Plan(outcome);

        Assert.False(plan.ClearSelection);
        Assert.Null(plan.ErrorMessage);
    }

    [Theory]
    [InlineData("Boom", "Boom")]
    [InlineData(null, StreamResolutionOutcomeUx.StreamUnavailableMessage)]
    [InlineData(" ", StreamResolutionOutcomeUx.StreamUnavailableMessage)]
    public void PlanException_AlwaysClearsAndAlwaysSaysSomething(string? exceptionMessage, string expected)
    {
        var plan = StreamResolutionOutcomeUx.PlanException(exceptionMessage);

        Assert.True(plan.ClearSelection);
        Assert.Equal(expected, plan.ErrorMessage);
    }
}
