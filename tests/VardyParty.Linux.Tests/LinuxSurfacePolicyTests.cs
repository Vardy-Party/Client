using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Kernel;
using VardyParty.Linux.Services;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Linux.Tests;

/// <summary>Client#252: without the in-app picture nothing is played, and the viewer is told.</summary>
public sealed class LinuxSurfacePolicyTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ASlowFirstSurface_IsStillUsed()
    {
        // Arrange
        var surface = _fixture.Create<string>();
        var slow = new TaskCompletionSource<string?>();

        // Act
        var waiting = LinuxSurfacePolicy.AcquireAsync(() => slow.Task, LinuxSurfacePolicy.PresenterWait);
        slow.SetResult(surface);
        var (presenter, failure) = await waiting;

        // Assert
        Assert.Same(surface, presenter);
        Assert.Null(failure);
    }

    [Theory]
    [InlineData(false, false, 3, true)]
    [InlineData(true, false, 3, false)]
    [InlineData(false, true, 3, false)]
    [InlineData(false, false, 4, false)]
    public void AnAttachThatWaited_ActsOnlyForTheSameRunningPlayback(
        bool closed, bool reopened, long currentAttach, bool expected)
    {
        // Arrange
        var asked = new TaskCompletionSource<PlaybackResult>();
        var current = reopened ? new TaskCompletionSource<PlaybackResult>() : asked;
        if (closed)
        {
            asked.SetResult(_fixture.Create<PlaybackResult>());
        }

        // Act
        var wanted = LinuxSurfacePolicy.StillWanted(asked.Task, current.Task, 3, currentAttach);

        // Assert
        Assert.Equal(expected, wanted);
    }

    [Fact]
    public async Task ASurfaceThatNeverComes_EndsInAMessage_WithNoVerdictOnTheStream()
    {
        // Arrange
        var never = new TaskCompletionSource<string?>();

        // Act
        var (presenter, failure) = await LinuxSurfacePolicy.AcquireAsync(() => never.Task, System.TimeSpan.FromMilliseconds(20));
        var result = LinuxSurfacePolicy.NoPictureResult();
        var plan = StreamResolutionOutcomeUx.Plan(new StreamResolutionOutcome { PlayerUnavailable = result.IsPlayerUnavailable, PlaybackResult = result });

        // Assert
        Assert.Null(presenter);
        Assert.NotNull(failure);
        Assert.True(result.IsPlayerUnavailable);
        Assert.False(result.IsRecoverable);
        Assert.Contains(LinuxSurfacePolicy.NoPictureDetail, plan.ErrorMessage, System.StringComparison.Ordinal);
    }
}
