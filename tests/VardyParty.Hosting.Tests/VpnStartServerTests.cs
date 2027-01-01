using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#457: which server the first tunnel of a process starts on.</summary>
public sealed class VpnStartServerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly FakeTimeProvider _time = new();
    private readonly ViewingActivity _activity = new();
    private readonly VpnServerMemory _tries = new();
    private readonly ChangeVersions _versions = new();
    private readonly InMemoryVpnUsePreferencesStore _preferences = new();

    [Fact]
    public async Task ARecommendedServer_IsPicked_AndHoldsAFind()
    {
        // Arrange
        var sut = Sut(ThereName);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.NotNull(pick);
        Assert.Equal(Moved, pick.Conf);
        Assert.True(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching);
        pick.Hold.Dispose();
        Assert.False(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(HereName)]
    [InlineData("zz-ccc-wg-009")]
    public async Task WithNoOtherServerToGoTo_NothingIsPicked(string? recommended)
    {
        // Arrange
        var sut = Sut(recommended);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.Null(pick);
        Assert.False(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching);
    }

    [Fact]
    public async Task AProfilePickedByHand_IsNotReplaced_AndNothingIsAsked()
    {
        // Arrange
        _preferences.SaveServerPickedByHand(true);
        var sut = Sut(ThereName);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.Null(pick);
        _fixture.GetMock<IBestVpnServerApi>().Verify(a => a.GetAsync(It.IsAny<CancellationToken>()), Times.Never);
        _fixture.GetMock<IVpnRelayList>().Verify(r => r.GetRelaysAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnswersThatDoNotComeInTime_AreNotWaitedFor()
    {
        // Arrange
        var sut = Sut(ThereName);
        _fixture.GetMock<IVpnRelayList>()
            .Setup(r => r.GetRelaysAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<IReadOnlyList<MullvadRelay>?>().Task);
        var picking = sut.PickAsync(Conf(), CancellationToken.None);
        var early = picking.IsCompleted;

        // Act
        _time.Advance(VpnStartServer.AnswerBudget);
        var pick = await picking.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.False(early);
        Assert.Null(pick);
        Assert.False(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching);
    }

    [Fact]
    public async Task AServerThatDidNotWorkJustNow_IsNotPicked()
    {
        // Arrange
        _tries.Note(ThereName, _time.GetUtcNow());
        var sut = Sut(ThereName);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.Null(pick);
    }

    [Fact]
    public async Task AServerThatWasNotJudged_CountsAsNotTried()
    {
        // Arrange
        var sut = Sut(ThereName);
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);
        Assert.NotNull(pick);

        // Act
        pick.NotJudged();

        // Assert
        Assert.False(_tries.TriedRecently(ThereName, _time.GetUtcNow()));
    }

    [Fact]
    public async Task AnAnswerOlderThanOneUsed_IsNotPicked()
    {
        // Arrange
        _versions.Report(new Dictionary<string, long> { [ChangeVersions.VpnBestServer] = 7 });
        var sut = Sut(ThereName, version: 3);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.Null(pick);
    }

    [Fact]
    public async Task AnAnswerOlderThanOneSeenLongAgo_IsPicked()
    {
        // Arrange
        var versions = new ChangeVersions(_time);
        versions.Report(new Dictionary<string, long> { [ChangeVersions.VpnBestServer] = 7 });
        var sut = Sut(ThereName, versions: versions);
        _time.Advance(VpnServerFollower.OlderAnswerIgnoredFor);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);
        pick?.Hold.Dispose();

        // Assert
        Assert.Equal(Moved, pick?.Conf);
    }

    [Fact]
    public async Task WhileSomethingPlays_NothingIsPicked()
    {
        // Arrange
        using var viewing = await _activity.BeginPlayingAsync();
        var sut = Sut(ThereName);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);

        // Assert
        Assert.Null(pick);
    }

    [Theory]
    [InlineData(ThereName)]
    [InlineData(HereName)]
    public async Task TheVersionOfAnAnswerUsed_IsRecorded(string recommended)
    {
        // Arrange
        var sut = Sut(recommended, version: 7);

        // Act
        var pick = await sut.PickAsync(Conf(), CancellationToken.None);
        pick?.Hold.Dispose();

        // Assert
        Assert.Equal(7, _versions.Reported(ChangeVersions.VpnBestServer));
    }

    [Fact]
    public async Task AnAnswerNotWaitedFor_IsNotCancelled_SinceThatCouldCancelASignInRefresh()
    {
        // Arrange
        var sut = Sut(ThereName);
        var asked = CancellationToken.None;
        _fixture.GetMock<IBestVpnServerApi>()
            .Setup(a => a.GetAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) =>
            {
                asked = token;
                return new TaskCompletionSource<BestVpnServerAnswer>().Task.WaitAsync(token);
            });
        var picking = sut.PickAsync(Conf(), CancellationToken.None);

        // Act
        _time.Advance(VpnStartServer.AnswerBudget);
        var pick = await picking.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Null(pick);
        Assert.False(asked.IsCancellationRequested);
    }

    private VpnStartServer Sut(string? recommended, long version = 0, ChangeVersions? versions = null)
    {
        _fixture.GetMock<IBestVpnServerApi>()
            .Setup(a => a.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BestVpnServerAnswer(recommended, version));
        var relays = _fixture.GetMock<IVpnRelayList>();
        relays.Setup(r => r.GetRelaysAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Relays);
        return new VpnStartServer(
            _fixture.GetMock<IBestVpnServerApi>().Object,
            () => relays.Object,
            _preferences,
            _activity,
            _tries,
            versions ?? _versions,
            NullLogger<VpnStartServer>.Instance,
            time: _time);
    }
}
