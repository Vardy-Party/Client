using System;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Unit tests for <see cref="VpnState"/>: how the role and the stage report key may change (Client#199).</summary>
public sealed class VpnStateTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(VpnRole.None, VpnRole.Watcher)]
    [InlineData(VpnRole.Watcher, VpnRole.Watcher)]
    [InlineData(VpnRole.Owner, VpnRole.Owner)]
    internal void Adopt_CommitsToAnExit_WithoutDemotingTheOwner(VpnRole from, VpnRole expected)
    {
        // Arrange
        var sut = StateIn(from);

        // Act
        sut.Adopt();

        // Assert
        Assert.Equal(expected, sut.Role);
    }

    [Theory]
    [InlineData(VpnRole.None, VpnRole.None)]
    [InlineData(VpnRole.Watcher, VpnRole.Watcher)]
    [InlineData(VpnRole.Owner, VpnRole.Watcher)]
    internal void StepDownAsOwner_LeavesAnOwnerCommitted(VpnRole from, VpnRole expected)
    {
        // Arrange
        var sut = StateIn(from);

        // Act
        sut.StepDownAsOwner();

        // Assert
        Assert.Equal(expected, sut.Role);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(false, false, false)]
    public void KeepsVpnOn_ForASavedOnOrAServerMove(bool? choice, bool heldThroughMove, bool expected)
    {
        // Arrange
        var sut = _fixture.Build<VpnState>().OmitAutoProperties().Create();
        sut.UseVpnChoice = choice;

        // Act
        sut.HeldThroughMove = heldThroughMove;

        // Assert
        Assert.Equal(expected, sut.KeepsVpnOn);
    }

    [Fact]
    public void ResetExit_ForgetsTheRoleAndTheExit_ButKeepsTheUsersChoiceAndProfile()
    {
        // Arrange
        var sut = StateIn(VpnRole.Owner);
        sut.ExitHost = _fixture.Create<string>();
        sut.TunnelToken = _fixture.Create<string>();
        sut.ActiveLocalTunnelPort = _fixture.Create<int>();
        sut.AttachedToLocalService = true;
        sut.UseVpn = true;
        sut.Conf = _fixture.Create<string>();

        // Act
        sut.ResetExit();

        // Assert
        Assert.Equal(VpnRole.None, sut.Role);
        Assert.False(sut.HasAdoptedExit);
        Assert.Null(sut.ExitHost);
        Assert.Null(sut.TunnelToken);
        Assert.Equal(0, sut.ActiveLocalTunnelPort);
        Assert.False(sut.AttachedToLocalService);
        Assert.True(sut.UseVpn);
        Assert.NotNull(sut.Conf);
    }

    [Fact]
    public void ClaimStageReport_SendsEachStageOnce_UntilItIsReleasedOrReset()
    {
        // Arrange
        var sut = new VpnState();
        var key = Math.Abs(_fixture.Create<int>());

        // Act
        var first = sut.ClaimStageReport(key);
        var repeat = sut.ClaimStageReport(key);
        sut.ReleaseStageReport(key);
        var afterFailedSend = sut.ClaimStageReport(key);
        sut.ResetStageReport();
        var afterNewExit = sut.ClaimStageReport(key);

        // Assert
        Assert.True(first);
        Assert.False(repeat);
        Assert.True(afterFailedSend);
        Assert.True(afterNewExit);
    }

    private static VpnState StateIn(VpnRole role)
    {
        var state = new VpnState();
        if (role == VpnRole.Owner)
        {
            state.BecomeOwner();
        }
        else if (role == VpnRole.Watcher)
        {
            state.Adopt();
        }

        return state;
    }

    [Fact]
    public void ForgettingTheExit_KeepsTheAttachCount_SoARunThatSpansBothStillSeesTheAttach()
    {
        // Arrange
        var state = _fixture.Build<VpnState>().OmitAutoProperties().Create();
        var asked = state.ExitAttaches;
        state.NoteExitAttached();

        // Act
        state.ResetExit();

        // Assert
        Assert.NotEqual(asked, state.ExitAttaches);
    }
}
