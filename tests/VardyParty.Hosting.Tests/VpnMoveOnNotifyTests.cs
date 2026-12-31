using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using static VardyParty.Hosting.Tests.VpnServerFixtures;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#456: the move happens as soon as the app is told; only a playing stream holds it.</summary>
public sealed partial class VpnServerFollowerTests
{
    [Fact]
    public async Task ASearchThatIsRunning_DoesNotHoldTheMove()
    {
        // Arrange
        var sut = Sut(ThereName);
        using var searching = await _activity.BeginSearchingAsync();

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal([Moved], _switches);
    }

    [Theory]
    [InlineData(true, 1)] // the local service is fetching for this device's own search, which starts again
    [InlineData(false, 0)]
    public async Task ALocalServiceUsingTheExit_HoldsTheMove_OnlyWhileNoSearchRuns(bool searching, int moves)
    {
        // Arrange
        var sut = Sut(ThereName);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(true);
        using var search = searching ? await _activity.BeginSearchingAsync() : null;

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.Equal(moves, _switches.Count);
    }

    [Fact]
    public async Task DuringASearch_TheExitStaysWantedAfterTheSearchHasStopped()
    {
        // Arrange — moving cancels the search; the coordinator asks again from inside the switch.
        var sut = Sut(ThereName);
        var tunnel = _fixture.GetMock<IVpnServerSwitch>();
        tunnel.SetupGet(t => t.LocalServiceUsingExit).Returns(true);
        var search = await _activity.BeginSearchingAsync();
        var wanted = false;
        tunnel.Setup(t => t.SwitchServerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<bool>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, Func<bool> stillWanted, CancellationToken _) =>
            {
                search.Dispose();
                wanted = stillWanted();
                return Task.FromResult(true);
            });

        // Act
        await sut.CheckAsync();

        // Assert
        Assert.True(wanted);
    }

    [Fact]
    public async Task WhileAStreamPlays_TheMoveWaits_AndHappensWhenPlaybackEnds()
    {
        // Arrange — a search is still running behind the player.
        var sut = Sut(ThereName);
        using var searching = await _activity.BeginSearchingAsync();
        var playing = await _activity.BeginPlayingAsync();
        await sut.CheckAsync();
        var whilePlaying = _switches.Count;

        // Act
        playing.Dispose();
        await sut.CheckAsync();

        // Assert
        Assert.Equal(0, whilePlaying);
        Assert.Single(_switches);
    }

    [Fact]
    public async Task APlayerOpenedDuringASwitch_WaitsForIt()
    {
        // Arrange
        var hold = _activity.TryBeginSwitch()!;
        var opening = _activity.BeginPlayingAsync();
        var openedDuringSwitch = opening.IsCompleted;

        // Act
        hold.Dispose();
        using var playing = await opening;

        // Assert
        Assert.False(openedDuringSwitch);
        Assert.True(_activity.IsPlaying);
        Assert.Null(_activity.TryBeginSwitch());
    }

    [Fact]
    public async Task PlaybackEnding_IsSaid_EvenWhileASearchStillRuns()
    {
        // Arrange
        var said = 0;
        _activity.MoveUnblocked += () => said++;
        using var searching = await _activity.BeginSearchingAsync();
        var playing = await _activity.BeginPlayingAsync();

        // Act
        playing.Dispose();

        // Assert
        Assert.Equal(1, said);
    }
}

/// <summary>Client#456: the route moving is what makes links old, whatever role this device has.</summary>
public sealed class VpnExitGenerationTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void ANewWayOut_MovesTheGeneration_AndBlockingDoesNot()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var transport = new VpnClientTransport(connection);
        var blocked = 0;
        connection.RouteBlocked += () => blocked++;
        var tunnel = _fixture.GetMock<IVpnDialer>().Object;
        var seen = new List<int>();

        // Act
        transport.Use(tunnel);
        seen.Add(connection.ExitGeneration);
        transport.Use(tunnel);
        seen.Add(connection.ExitGeneration);
        transport.Use(FailClosedDialer.Instance);
        seen.Add(connection.ExitGeneration);
        transport.Use(AutoMoqFixture.Create().GetMock<IVpnDialer>().Object);
        seen.Add(connection.ExitGeneration);
        transport.Clear();
        seen.Add(connection.ExitGeneration);
        transport.Clear();
        seen.Add(connection.ExitGeneration);

        // Assert
        Assert.Equal([1, 1, 1, 2, 3, 3], seen);
        Assert.Equal(1, blocked);
    }

    [Fact]
    public void AnExitChange_WakesAHarvestWaiter()
    {
        // Arrange
        var connection = new LocalServiceConnection();
        var waiting = connection.RouteChanged;

        // Act
        connection.NoteExitChanged();

        // Assert
        Assert.True(waiting.IsCompleted);
    }
}

/// <summary>Client#456 end to end: the announced server, the real coordinator and a search or a player.</summary>
public sealed partial class VpnProfileSwitchTests
{
    [Fact]
    public async Task AnAnnouncedServer_DuringASearch_MovesAtOnce_AndTheSearchRunsAgainOnTheNewExit()
    {
        // Arrange
        var rig = await ConnectedRig();
        var generations = new List<int>();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = _fixture.GetMock<IStreamResolutionOrchestrator>();
        orchestrator.Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .Returns(async (Game _, IPlaybackLauncher _, CancellationToken token) =>
            {
                generations.Add(_connection.ExitGeneration);
                if (generations.Count == 1)
                {
                    running.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                return new StreamResolutionOutcome();
            });
        var app = new ViewingAwareStreamResolutionOrchestrator(orchestrator.Object, _activity, _connection);
        var search = app.StartAsync(_fixture.Create<Game>(), _fixture.GetMock<IPlaybackLauncher>().Object);
        await running.Task;
        var before = _connection.ExitGeneration;
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);

        // Act
        follower.Start();
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(Moved, rig.TunnelStarts[^1]);
        Assert.Equal(2, generations.Count);
        Assert.True(generations[1] > before);
    }

    [Fact]
    public async Task AnAnnouncedServer_WhileAStreamPlays_LeavesItAlone_UntilPlaybackEnds()
    {
        // Arrange
        var rig = await ConnectedRig();
        var closed = new TaskCompletionSource<PlaybackResult>();
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(closed.Task);
        var searchToken = CancellationToken.None;
        var orchestrator = _fixture.GetMock<IStreamResolutionOrchestrator>();
        orchestrator.Setup(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()))
            .Returns(async (Game _, IPlaybackLauncher launcher, CancellationToken token) =>
            {
                searchToken = token;
                var result = await launcher.PlayVideoAsync("https://cdn.example.test/live.m3u8", "https://streams.example.test/1", "title");
                return new StreamResolutionOutcome { PlaybackResult = result, UserClosed = true };
            });
        var app = new ViewingAwareStreamResolutionOrchestrator(orchestrator.Object, _activity, _connection);
        var session = app.StartAsync(_fixture.Create<Game>(), player.Object);
        await Until(() => _activity.IsPlaying);
        using var follower = Follower(rig, HttpStatusCode.OK, ThereName);
        follower.Start();
        await Until(() => follower.Waiting is not null);
        var startsWhilePlaying = rig.TunnelStarts.Count;
        var cancelledWhilePlaying = searchToken.IsCancellationRequested;

        // Act
        closed.SetResult(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        await session;
        await Until(() => rig.TunnelStarts.Count == 2 && !(_activity.IsSearching || _activity.IsPlaying || _activity.IsSwitching));

        // Assert
        Assert.Equal(1, startsWhilePlaying);
        Assert.False(cancelledWhilePlaying);
        Assert.Equal(Moved, rig.TunnelStarts[^1]);
        orchestrator.Verify(o => o.StartAsync(It.IsAny<Game>(), It.IsAny<IPlaybackLauncher>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
