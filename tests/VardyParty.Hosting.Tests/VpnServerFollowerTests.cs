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
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#424: when this device's tunnel may move to the best server.</summary>
public sealed partial class VpnServerFollowerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly InMemoryVpnUsePreferencesStore _preferences = new();
    private readonly InMemoryVpnProfileStore _profiles = new();
    private readonly ViewingActivity _activity = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _switches = [];
    private bool _attempted = true;

    // ---- business rules ----

    [Fact]
    public async Task ARecommendedServer_IsApplied()
    {
        // Arrange
        var sut = Sut(ThereName);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal([Moved], _switches);
    }

    [Theory]
    [InlineData(null)] // 404: none is set
    [InlineData("zz-ccc-wg-009")] // not in the provider's list
    public async Task WithNoUsableRecommendation_NothingChanges(string? server)
    {
        // Arrange
        var sut = Sut(server);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task WhileSomethingPlaysOrAFindRuns_NothingChanges_UntilItEnds()
    {
        // Arrange
        var sut = Sut(ThereName);
        var viewing = await _activity.BeginPlayingAsync();
        await sut.CheckAsync();
        var whileViewing = _switches.Count;

        // Act
        viewing.Dispose();
        await sut.CheckAsync();

        // Assert
        Assert.Equal(0, whileViewing);
        Assert.Single(_switches);
    }

    [Fact]
    public async Task WhileAnotherDeviceRelaysThroughThisOne_NothingChanges()
    {
        // Arrange
        var sut = Sut(ThereName);
        _fixture.GetMock<IVpnServerSwitch>().SetupGet(t => t.ExitClientCount).Returns(1);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task WithoutATunnelOfItsOwn_TheRecommendationIsNotEvenAskedFor()
    {
        // Arrange
        var sut = Sut(ThereName);
        _fixture.GetMock<IVpnServerSwitch>().SetupGet(t => t.OwnTunnelProfile).Returns((string?)null);

        // Act
        await sut.CheckAsync();

        // Assert
        _fixture.GetMock<IBestVpnServerApi>().Verify(a => a.GetAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task AProfilePickedByHand_StaysPut_UntilAutomaticIsChosenAgain()
    {
        // Arrange
        var sut = Sut(ThereName);
        await _profiles.SaveAsync(Moved);
        await sut.SupplyHandPickedAsync(Conf(), () => _profiles.SaveAsync(Conf()));
        await sut.CheckAsync();
        var whilePinned = _switches.Count;

        // Act
        await sut.ChooseAutomaticAsync();
        await sut.CheckAsync();

        // Assert
        Assert.Equal(0, whilePinned);
        Assert.Single(_switches);
    }

    [Theory]
    [InlineData(false)] // the first profile on this device
    [InlineData(true)] // the same profile again
    public async Task AFirstOrUnchangedProfile_IsNotAHandPick(bool alreadySaved)
    {
        // Arrange
        var sut = Sut(ThereName);
        if (alreadySaved)
        {
            await _profiles.SaveAsync(Conf());
        }

        // Act
        await sut.SupplyHandPickedAsync(Conf(), () => _profiles.SaveAsync(Conf()));

        // Assert
        Assert.False(sut.PickedByHand);
    }

    [Fact]
    public async Task APickThatWasRolledBack_IsNotAHandPick()
    {
        // Arrange — the previous profile is still the saved one after applying.
        var sut = Sut(ThereName);
        await _profiles.SaveAsync(Moved);

        // Act
        await sut.SupplyHandPickedAsync(Conf(), () => Task.CompletedTask);

        // Assert
        Assert.False(sut.PickedByHand);
    }

    [Fact]
    public async Task WhileAPickIsBeingApplied_NothingMoves()
    {
        // Arrange
        var sut = Sut(ThereName);
        var during = -1;

        // Act
        await sut.SupplyHandPickedAsync(Conf(), async () =>
        {
            await sut.CheckAsync();
            during = _switches.Count;
        });

        // Assert
        Assert.Equal(0, during);
    }

    [Fact]
    public async Task WhileALocalServiceFetchesThroughThisDevice_NothingChanges()
    {
        // Arrange — a Find on the same machine leaves the count of other devices at zero.
        var sut = Sut(ThereName);
        _fixture.GetMock<IVpnServerSwitch>().SetupGet(t => t.LocalServiceUsingExit).Returns(true);

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Empty(_switches);
    }

    [Fact]
    public async Task AMoveThatNeverRestartedTheTunnel_IsNotCountedAsTried()
    {
        // Arrange
        var sut = Sut(ThereName);
        _attempted = false;
        await sut.CheckAsync();

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal(2, _switches.Count);
    }

    [Fact]
    public async Task AServerThatDidNotTake_IsNotTriedAgainForAnHour()
    {
        // Arrange — the running profile stays the same, as after a failed switch.
        var sut = Sut(ThereName);
        await sut.CheckAsync();
        _time.Advance(VpnServerFollower.RefreshInterval);
        await sut.CheckAsync();
        var soon = _switches.Count;

        // Act
        _time.Advance(VpnServerFollower.RetryAfter);
        await sut.CheckAsync();

        // Assert
        Assert.Equal(1, soon);
        Assert.Equal(2, _switches.Count);
    }

    // ---- unit: viewing activity ----

    [Fact]
    public async Task AFindStartedDuringASwitch_WaitsForIt()
    {
        // Arrange
        var hold = _activity.TryBeginSwitch()!;
        var inner = _fixture.GetMock<IStreamResolutionOrchestrator>();
        inner.Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StreamResolutionOutcome());
        var sut = new ViewingAwareStreamResolutionOrchestrator(inner.Object, _activity);
        var find = sut.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
        var startedDuringSwitch = find.IsCompleted;

        // Act
        hold.Dispose();
        await find;

        // Assert
        Assert.False(startedDuringSwitch);
        Assert.False(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching);
    }

    [Fact]
    public async Task ARunningFind_RefusesASwitch_AndSaysWhenItEnds()
    {
        // Arrange
        var ended = 0;
        _activity.MoveUnblocked += () => ended++;
        var first = await _activity.BeginPlayingAsync();
        var second = await _activity.BeginPlayingAsync();
        first.Dispose();
        var refused = _activity.TryBeginSwitch();

        // Act
        second.Dispose();

        // Assert
        Assert.Null(refused);
        Assert.Equal(1, ended);
        Assert.NotNull(_activity.TryBeginSwitch());
    }

    private VpnServerFollower Sut(string? recommended, ChangeVersions? versions = null)
    {
        var api = _fixture.GetMock<IBestVpnServerApi>();
        api.Setup(a => a.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new BestVpnServerAnswer(recommended));
        var relays = _fixture.GetMock<IVpnRelayList>();
        relays.Setup(r => r.GetRelaysAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Relays);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.OwnTunnelProfile).Returns(Conf());
        tunnel.SetupGet(t => t.ExitClientCount).Returns(0);
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(false);
        tunnel.Setup(t => t.SwitchServerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string moved, Func<bool> _, CancellationToken _) =>
            {
                _switches.Add(moved);
                return Task.FromResult(_attempted);
            });
        return new VpnServerFollower(
            api.Object, relays.Object, tunnel.Object, _profiles, _preferences, _activity,
            NullLogger<VpnServerFollower>.Instance, time: _time, versions: versions);
    }
}
