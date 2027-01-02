using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using Rig = VardyParty.Hosting.Tests.VpnCoordinatorScenarioTests.Rig;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#436: the tunnel program exits while something else is still starting VPN. The exit is acted on and VPN is
/// never reported on for a dead tunnel. With a saved On, which these turn-ons save, traffic stays blocked until a
/// tunnel runs again; the unsaved default still goes back to direct after 45 s (Client#438).
/// Tests that look at the blocked state hold the restart's wait, so the restart cannot slip past them.
/// </summary>
public sealed class VpnTunnelExitTests
{
    private const string Reconnecting = "VPN is reconnecting.";

    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(30);

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    /// <summary>Counts starts; the start numbers in <paramref name="dieOn"/> exit before they return.</summary>
    private static Func<int> CountStarts(Rig rig, params int[] dieOn)
    {
        var starts = 0;
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Array.IndexOf(dieOn, Interlocked.Increment(ref starts)) >= 0)
                {
                    rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
                }

                return Task.CompletedTask;
            });
        return () => Volatile.Read(ref starts);
    }

    /// <summary>Holds every restart attempt until the returned source is completed.</summary>
    private static TaskCompletionSource HoldRestarts(Rig rig)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sut.RestartDelay = (_, cancellationToken) => release.Task.WaitAsync(cancellationToken);
        return release;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cap = new CancellationTokenSource(Cap);
        while (!condition())
        {
            await Task.Delay(20, cap.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExitDuringTheFirstTurnOn_WithASavedOn_LeavesTrafficBlockedAndVpnNotReportedOn(bool noLocalService)
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Service.Down = noLocalService;
        var starts = CountStarts(rig, 1);
        HoldRestarts(rig);

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Assert
        Assert.Equal(1, starts());
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.Equal(Reconnecting, rig.Sut.Status);
        Assert.Equal(0, route.Dials);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExitDuringTheFirstTurnOn_IsFollowedByARestartThatConnects(bool noLocalService)
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Service.Down = noLocalService;
        var starts = CountStarts(rig, 1);

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(2, starts());
        Assert.True(rig.Sut.Enabled);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AnExitWhileTheExitIsBeingAttached_BlocksTheInstalledRouteAtOnce()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var starts = CountStarts(rig);
        IVpnDialer? duringAttach = null;
        var restart = HoldRestarts(rig);
        rig.Service.OnEnable = () =>
        {
            if (duringAttach is null)
            {
                rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
                duringAttach = rig.Transport.CurrentDialer;
            }
        };

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        var status = rig.Sut.Status;
        restart.SetResult();
        await WaitForAsync(() => starts() == 2 && rig.Sut.Status != Reconnecting);

        // Assert
        Assert.Same(FailClosedDialer.Instance, duringAttach);
        Assert.Equal(Reconnecting, status);
    }

    [Fact]
    public async Task AnExitWhileTakingTheExitOver_RestartsTheTunnel()
    {
        // Arrange
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(VpnCoordinatorScenarioTests.Conf(), CancellationToken.None);
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, store: store, ownRoute: route.Factory);
        rig.Service.Current = new VpnSnapshot(
            true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token",
            ExitCertSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        await rig.Sut.SetEnabledAsync(true);
        var starts = CountStarts(rig, 1);
        var restart = HoldRestarts(rig);

        // Act
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        await rig.Sut.RefreshAsync();
        var afterTakeover = rig.Sut.ConnectionState;
        restart.SetResult();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, afterTakeover);
        Assert.Equal(2, starts());
    }

    [Fact]
    public async Task AnExitDuringARestart_IsNotIgnored()
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        var starts = CountStarts(rig, 2);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var dialsBefore = route.Dials;

        // Act
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        await WaitForAsync(() => starts() == 3);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(dialsBefore + 1, route.Dials);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task TurningVpnOffAfterAnExitDuringTurnOn_DoesNotRestartTheTunnel()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var starts = CountStarts(rig, 1);
        var restart = HoldRestarts(rig);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Act
        await rig.Sut.SetEnabledAsync(false);
        restart.SetResult();
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);

        // Assert
        Assert.Equal(1, starts());
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    /// <summary>This device is attached as the exit and connected; the restart after the next exit is held.</summary>
    private async Task<(Rig Rig, TaskCompletionSource Restart)> AttachedExitAsync(
        Func<int, IVpnDialer>? ownRoute = null,
        VpnCoordinatorScenarioTests.LogCapture? logger = null)
    {
        var rig = new Rig(_fixture, ownRoute: ownRoute ?? new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory, logger: logger);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        return (rig, HoldRestarts(rig));
    }

    [Fact]
    public async Task AnExitWhileAPollHoldsTheGate_IsSaidAtOnce()
    {
        // Arrange
        var (rig, _) = await AttachedExitAsync();
        using var owned = rig;
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.GetHold = poll;
        var polling = rig.Sut.RefreshAsync();
        await rig.Service.GetHeld.Task.WaitAsync(Cap);

        // Act
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        var status = rig.Sut.Status;
        poll.SetResult();
        await polling;

        // Assert
        Assert.Equal(Reconnecting, status);
        Assert.Equal(Reconnecting, rig.Sut.Status);
    }

    [Fact]
    public async Task PollsWhileTheTunnelIsGone_AnnounceNothingNew()
    {
        // Arrange
        var (rig, _) = await AttachedExitAsync();
        using var owned = rig;
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        await rig.Sut.RefreshAsync();
        var announced = rig.Log.Count;

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(announced, rig.Log.Count);
        Assert.Equal(Reconnecting, rig.Sut.Status);
    }

    [Fact]
    public async Task APollDuringTheBackoff_DoesNotOfferTheDeadTunnelAsTheLanExit()
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Service.Down = true;
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        HoldRestarts(rig);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        rig.Service.Down = false;
        rig.Service.EnableFailure = new InvalidOperationException(_fixture.Create<string>());

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(0, rig.Service.Stores);
        Assert.Equal(0, rig.Service.Enables);
        Assert.Equal(Reconnecting, rig.Sut.Status);
    }

    [Theory]
    [InlineData("VPN is on (this device). Reconnecting to local-service (retrying).")]
    [InlineData("VPN is on (this device). local-service reports: no answer")]
    [InlineData("VPN is on. Exit is not ready yet.")]
    public async Task WhileTheTunnelIsGone_NoStatusLineSaysVpnIsOn(string line)
    {
        // Arrange
        var (rig, _) = await AttachedExitAsync();
        using var owned = rig;
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);

        // Act
        ((IVpnStatusSink)rig.Sut).SetStatus(line);

        // Assert
        Assert.Equal(Reconnecting, rig.Sut.Status);
    }

    [Fact]
    public async Task ARestartOnAnotherPortThatCannotReattach_LeavesNothingDiallingTheOldPort_AndThePollAttachesAgain()
    {
        // Arrange
        const int newPort = 25999;
        var dialled = new List<int>();
        var (rig, restart) = await AttachedExitAsync(port =>
        {
            var dialer = AutoMoqFixture.Create().GetMock<IVpnDialer>();
            dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lock (dialled)
                    {
                        dialled.Add(port);
                    }

                    return Task.FromResult<Stream>(new MemoryStream());
                });
            return dialer.Object;
        });
        using var owned = rig;
        var lanExit = ((VpnCarrierRequest)rig.Carrier.Invocations
            .Single(i => i.Method.Name == nameof(IVpnCarrierHost.StartAsync)).Arguments[0]).LocalExit!;
        rig.Tunnel.SetupGet(t => t.HttpPort).Returns(newPort);
        rig.Service.EnableFailure = new InvalidOperationException(_fixture.Create<string>());
        rig.Carrier.Invocations.Clear();
        rig.Exit.Invocations.Clear();

        // Act
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        restart.SetResult();
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);
        lock (dialled)
        {
            dialled.Clear();
        }

        await lanExit.DialAsync("example.test", 443, CancellationToken.None);
        var reached = dialled.ToArray();
        var releases = rig.Service.Disables;
        var carrierStops = rig.Carrier.Invocations.Count(i => i.Method.Name == nameof(IVpnCarrierHost.StopAsync));
        rig.Service.EnableFailure = null;
        var enables = rig.Service.Enables;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Contains(newPort, reached);
        Assert.DoesNotContain(VpnCoordinator.WireProxyHttpPort, reached);
        Assert.Equal(0, releases);
        Assert.True(carrierStops > 0);
        Assert.Equal(enables + 1, rig.Service.Enables);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    /// <summary>Restarts the tunnel once with the re-attach set up to fail, and waits for that attempt to end.</summary>
    private static async Task RestartOnceAsync(Rig rig, TaskCompletionSource restart)
    {
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        restart.SetResult();
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);
    }

    private static VpnSnapshot AnotherDevicesExit() => new(
        true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token",
        ExitCertSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedReattach_KeepsTheClaim_AndTheNextPollAttaches(bool failsAfterEnable)
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        if (failsAfterEnable)
        {
            rig.Carrier.SetupSequence(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException(_fixture.Create<string>()))
                .Returns(Task.CompletedTask);
        }
        else
        {
            rig.Service.EnableFailure = new InvalidOperationException(_fixture.Create<string>());
        }

        // Act
        await RestartOnceAsync(rig, restart);
        var releases = rig.Service.Disables;
        var statusAfterFailure = rig.Sut.Status;
        rig.Service.EnableFailure = null;
        var enables = rig.Service.Enables;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(0, releases);
        Assert.StartsWith("VPN is on (this device). Reconnecting", statusAfterFailure);
        Assert.Equal(enables + 1, rig.Service.Enables);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task ARestartOfTheAttachedExit_RotatesItsOwnClaimAndStaysTheExit()
    {
        // Arrange — the claim is still enabled, so local-service refuses anyone who does not present its token.
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var token = rig.Service.Current!.TunnelToken;
        var enables = rig.Service.Enables;

        // Act
        await RestartOnceAsync(rig, restart);

        // Assert
        Assert.Equal(enables + 1, rig.Service.Enables);
        Assert.Equal(token, rig.Service.Current!.TunnelToken);
        Assert.True(rig.Service.Current.ExitReady);
        Assert.Equal(0, rig.Service.Disables);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task ARetryThatKeepsFailingTheSameWay_IsLoggedOnce()
    {
        // Arrange
        var log = new VpnCoordinatorScenarioTests.LogCapture();
        var (rig, restart) = await AttachedExitAsync(logger: log);
        using var owned = rig;
        rig.Service.EnableFailure = new InvalidOperationException(_fixture.Create<string>());

        // Act
        await RestartOnceAsync(rig, restart);
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Single(log.Warnings, w => w.StartsWith("VPN exit could not be attached again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningVpnOffAfterAReattachThatFailedPastEnable_ReleasesWithTheLatestToken(bool releaseFails)
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        rig.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));
        await RestartOnceAsync(rig, restart);
        var latest = rig.Service.Current!.TunnelToken;
        if (releaseFails)
        {
            rig.Service.DisableFailure = new IOException(_fixture.Create<string>());
        }

        rig.Exit.Invocations.Clear();
        rig.Carrier.Invocations.Clear();

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Equal(latest, rig.Service.ReleasedToken);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        rig.Exit.Verify(e => e.StopAsync(), Times.AtLeastOnce);
        rig.Carrier.Verify(c => c.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task AReattachRefusedBecauseAnotherDeviceHoldsTheExit_StandsDownAtOnce()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        rig.Sut.RemoteDialerFactory = (_, _, _) => AutoMoqFixture.Create().GetMock<IVpnDialer>().Object;
        rig.Service.OnEnable = () => rig.Service.Current = AnotherDevicesExit();
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act
        await RestartOnceAsync(rig, restart);
        await WaitForAsync(() => rig.Sut.UsesRemoteExit);

        // Assert
        Assert.True(rig.Sut.UsesRemoteExit);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task ADeadStandaloneTunnel_StillStandsDownForAnotherDevicesLiveExit()
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Sut.RemoteDialerFactory = (_, _, _) => AutoMoqFixture.Create().GetMock<IVpnDialer>().Object;
        rig.Service.Down = true;
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        HoldRestarts(rig);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        rig.Service.Down = false;
        rig.Service.Current = AnotherDevicesExit();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.UsesRemoteExit);
        Assert.Equal(0, rig.Service.Enables);
    }

    [Fact]
    public async Task APollWhileTheAttachedExitsTunnelIsGone_DoesNotMarkItReady()
    {
        // Arrange
        var (rig, _) = await AttachedExitAsync();
        using var owned = rig;
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(false);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        rig.Service.Current = rig.Service.Current! with { ExitReady = false };
        rig.Carrier.Invocations.Clear();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Service.Current!.ExitReady);
        rig.Carrier.Verify(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- Client#439: an exit that cannot attach again stops its tunnel before the claim can be taken ----

    private static readonly TimeSpan PollStep = TimeSpan.FromSeconds(5);

    /// <summary>Whether this device's tunnel program is running, as its host was last told.</summary>
    private sealed class TunnelRunning
    {
        private volatile bool _running = true;

        public TunnelRunning(Rig rig, Action? onStart = null)
        {
            rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string _, int _, CancellationToken cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    onStart?.Invoke();
                    Starts++;
                    _running = true;
                    return Task.CompletedTask;
                });
            rig.Tunnel.Setup(t => t.StopAsync()).Returns(() =>
            {
                _running = false;
                return Task.CompletedTask;
            });
        }

        public bool Value => _running;

        public int Starts { get; private set; }
    }

    /// <summary>local-service: a claim whose owner's carrier is closed is not a live exit.</summary>
    private static void FollowCarrier(Rig rig) =>
        rig.Carrier.Setup(c => c.StopAsync()).Returns(() =>
        {
            if (rig.Service.Current is { } claim && claim.ListenHost == "192.0.2.20")
            {
                rig.Service.Current = claim with { ExitReady = false };
            }

            return Task.CompletedTask;
        });

    private void FailCarrier(Rig rig) =>
        rig.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));

    private static void RestoreCarrier(Rig rig) =>
        rig.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns((VpnCarrierRequest _, CancellationToken cancellationToken) => Rig.Unless(cancellationToken));

    private static async Task PollAsync(Rig rig, int times)
    {
        for (var i = 0; i < times; i++)
        {
            rig.Time.Advance(PollStep);
            await rig.Sut.RefreshAsync();
        }
    }

    /// <summary>An attached exit whose tunnel restarted and could not attach again for long enough to be stopped.</summary>
    private async Task<(Rig Rig, TunnelRunning Tunnel)> StoppedExitAsync()
    {
        var (rig, restart) = await AttachedExitAsync();
        var tunnel = new TunnelRunning(rig);
        FollowCarrier(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        await PollAsync(rig, 4);
        return (rig, tunnel);
    }

    [Fact]
    public async Task TheStopIsCountedFromTheTunnelExit_AndNeedsNoPollOrRestart()
    {
        // Arrange
        var (rig, _) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter);

        // Assert
        Assert.True(VpnCarrierLifecycle.ReattachStopAfter < VpnCoordinator.StaleClaimGrace);
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task APollStuckReadingTheClaim_DoesNotDelayTheStop()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.GetHold = read;
        var poll = rig.Sut.RefreshAsync();
        await rig.Service.GetHeld.Task.WaitAsync(Cap);

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter);
        var runningWhileStuck = tunnel.Value;
        read.SetResult();
        await poll;

        // Assert
        Assert.False(runningWhileStuck);
        Assert.False(tunnel.Value);
    }

    [Fact]
    public async Task ASecondExitNearTheStop_WithAHangingAttach_IsStoppedOnTime()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter - TimeSpan.FromSeconds(3));
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns((VpnCarrierRequest _, CancellationToken cancellationToken) =>
            {
                hanging.TrySetResult();
                return Task.Delay(Timeout.Infinite, cancellationToken);
            });
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        await hanging.Task.WaitAsync(Cap);

        // Act
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AnUnsavedDefaultWhoseTunnelIsStopped_StaysBlocked_AndNeverGoesDirect()
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        rig.Service.ServedProfile = VpnCoordinatorScenarioTests.Conf();
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var restart = HoldRestarts(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);

        // Act
        await PollAsync(rig, 24);

        // Assert
        Assert.Null(rig.Prefs.LoadUseVpn());
        Assert.True(rig.Sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task AFocusedKeyHolder_KeepsItsTunnel_AndTakesBackAClaimThatIsNotReady()
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory, keepsKey: true);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var restart = HoldRestarts(rig);
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        RestoreCarrier(rig);
        rig.Service.Current = AnotherDevicesExit() with { ExitReady = false };

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.True(tunnel.Value);
        Assert.Equal(1, rig.Service.TakeoverEnables);
        Assert.Equal("192.0.2.20", rig.Service.Current!.ListenHost);
        Assert.True(rig.Service.Current.ExitReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProfileLocalServiceLost_IsStoredAgain_AndTheExitRecovers(bool afterTheStop)
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        if (afterTheStop)
        {
            await PollAsync(rig, 4);
        }

        rig.Service.Current = new VpnSnapshot(false, false, false, null, null, null, null, null);
        RestoreCarrier(rig);
        var stores = rig.Service.Stores;

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.Equal(stores + 1, rig.Service.Stores);
        Assert.True(rig.Service.Current!.ExitReady);
        Assert.True(tunnel.Value);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AnExitLocalServiceCannotReachAfterTheStop_IsStoppedAgain()
    {
        // Arrange
        var (rig, tunnel) = await StoppedExitAsync();
        using var owned = rig;
        RestoreCarrier(rig);
        rig.Service.ExitProxyUnreachable = true;

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(tunnel.Value);
        Assert.False(rig.Service.Current!.ExitReady);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AReattachThatKeepsFailing_LeavesTheTunnelRunningUntilTheStopIsDue_ThenStopsIt()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        FollowCarrier(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);

        // Act
        await PollAsync(rig, 3);
        var runningBeforeDue = tunnel.Value;
        await PollAsync(rig, 3);

        // Assert
        Assert.True(runningBeforeDue);
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.StartsWith("VPN is on. This device could not join local-service", rig.Sut.Status);
        Assert.Equal(1, tunnel.Starts);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task AReattachThatSucceedsLate_StartsTheTunnelAfterTheClaimAndBeforeMarkingItReady()
    {
        // Arrange
        var (rig, _) = await StoppedExitAsync();
        using var owned = rig;
        VpnSnapshot? claimAtStart = null;
        var tunnel = new TunnelRunning(rig, () => claimAtStart = rig.Service.Current);
        RestoreCarrier(rig);

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.True(claimAtStart!.Enabled);
        Assert.False(claimAtStart.ExitReady);
        Assert.True(rig.Service.Current!.ExitReady);
        Assert.Equal(1, tunnel.Starts);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task ATunnelThatWillNotStartAfterTheLateAttach_LeavesTheClaimNotReadyAndTrafficBlocked()
    {
        // Arrange
        var (rig, _) = await StoppedExitAsync();
        using var owned = rig;
        RestoreCarrier(rig);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(rig.Service.Current!.ExitReady);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.StartsWith("VPN is on. This device's VPN tunnel would not start", rig.Sut.Status);
    }

    [Fact]
    public async Task ALocalServiceThatStopsAnswering_StopsTheTunnel_AndItsReturnStartsItAgain()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        rig.Service.Down = true;
        await RestartOnceAsync(rig, restart);

        // Act
        await PollAsync(rig, 6);
        var runningWhileDown = tunnel.Value;
        rig.Service.Down = false;
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        await PollAsync(rig, 1);

        // Assert
        Assert.False(runningWhileDown);
        Assert.True(tunnel.Value);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AnAttachThatHangs_IsGivenUpWhenTheStopIsDue()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns((VpnCarrierRequest _, CancellationToken cancellationToken) =>
            {
                hanging.TrySetResult();
                return Task.Delay(Timeout.Infinite, cancellationToken);
            });
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        restart.SetResult();
        await hanging.Task.WaitAsync(Cap);

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter);
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task TurningVpnOffWhileTheTunnelIsStopped_ReleasesTheClaimAndStartsNothing()
    {
        // Arrange
        var (rig, tunnel) = await StoppedExitAsync();
        using var owned = rig;
        var latest = rig.Service.Current!.TunnelToken;

        // Act
        await rig.Sut.SetEnabledAsync(false);
        await PollAsync(rig, 2);

        // Assert
        Assert.Equal(latest, rig.Service.ReleasedToken);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        Assert.False(tunnel.Value);
    }

    [Fact]
    public async Task ClosingTheAppWhileTheTunnelIsStopped_ReleasesTheClaim()
    {
        // Arrange
        var (rig, _) = await StoppedExitAsync();
        var latest = rig.Service.Current!.TunnelToken;

        // Act
        rig.Dispose();

        // Assert
        Assert.Equal(latest, rig.Service.ReleasedToken);
    }

    [Fact]
    public async Task ASuspendedAppWhoseTunnelIsStopped_ReleasesTheClaim_AndStartsAfreshInFront()
    {
        // Arrange
        var (rig, tunnel) = await StoppedExitAsync();
        using var owned = rig;
        var latest = rig.Service.Current!.TunnelToken;

        // Act
        await rig.Sut.SetForegroundAsync(false);
        var runningBehind = tunnel.Value;
        RestoreCarrier(rig);
        await rig.Sut.SetForegroundAsync(true);

        // Assert
        Assert.Equal(latest, rig.Service.ReleasedToken);
        Assert.False(runningBehind);
        Assert.True(tunnel.Value);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AnotherDevicesClaimThatIsNotReadyYet_StopsThisTunnelAtOnce()
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        rig.Service.Current = AnotherDevicesExit() with { ExitReady = false };

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    /// <summary>
    /// Two devices on one local-service: the second may get the claim only once the first's tunnel is stopped,
    /// whether it takes over a claim left unready or local-service releases it first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWatcherThatBecomesTheExit_NeverStartsWhileTheFirstDevicesTunnelIsRunning(bool claimReleased)
    {
        // Arrange
        var (first, restart) = await AttachedExitAsync();
        using var ownedFirst = first;
        var firstTunnel = new TunnelRunning(first);
        FollowCarrier(first);
        first.Service.ReleaseGoneOwnersBy(first.Time);
        var other = AutoMoqFixture.Create(); // its own mocks: its own tunnel, carrier and LAN exit
        using var second = new Rig(other, service: first.Service, time: first.Time, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(other).Factory);
        second.Exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns("192.0.2.21");
        second.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.21", 48733, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        second.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        second.Sut.RemoteDialerFactory = (_, _, _) => AutoMoqFixture.Create().GetMock<IVpnDialer>().Object;
        first.Sut.RemoteDialerFactory = second.Sut.RemoteDialerFactory;
        first.Service.ServedProfile = VpnCoordinatorScenarioTests.Conf();
        await second.Sut.SetEnabledAsync(true);
        bool? firstRunningAtTakeover = null;
        var secondTunnel = new TunnelRunning(second, () => firstRunningAtTakeover ??= firstTunnel.Value);
        if (claimReleased)
        {
            // Failing before the claim is rotated leaves it seen, so local-service releases it once it is gone.
            first.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException(_fixture.Create<string>()));
        }
        else
        {
            FailCarrier(first);
        }

        await RestartOnceAsync(first, restart);
        var takeoversBefore = first.Service.TakeoverEnables;

        // Act
        for (var i = 0; i < 10; i++)
        {
            first.Time.Advance(PollStep);
            await second.Sut.RefreshAsync();
            await first.Sut.RefreshAsync();
        }

        // Assert
        Assert.Equal(1, secondTunnel.Starts);
        Assert.Equal(claimReleased ? 0 : 1, first.Service.TakeoverEnables - takeoversBefore);
        Assert.False(firstRunningAtTakeover);
        Assert.False(firstTunnel.Value);
        Assert.True(first.Sut.UsesRemoteExit);
    }

    [Fact]
    public async Task EndToEnd_WhileStoppedTheLanExitReachesNothing_AndAfterTheLateAttachItDialsTheNewProgram()
    {
        // Arrange
        using var program = new LoopbackProgram();
        using var rig = new Rig(_fixture, ownRoute: port => new WireProxyDialer(port));
        rig.Tunnel.SetupGet(t => t.HttpPort).Returns(() => program.Port);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                program.Start();
                return Task.CompletedTask;
            });
        rig.Tunnel.Setup(t => t.StopAsync()).Returns(() =>
        {
            program.ExitButKeepThePort();
            return Task.CompletedTask;
        });
        IVpnDialer? lanExit = null;
        rig.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IVpnDialer, string, CancellationToken>((dialer, _, _) => lanExit = dialer)
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        var restart = HoldRestarts(rig);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        await PollAsync(rig, 4);
        var stoppedPort = program.Port;
        // Another program takes the port the stopped tunnel had.
        var squatter = program.ExitButKeepThePort()!;
        using var dialCap = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        var whileStopped = await Record.ExceptionAsync(() => lanExit!.DialAsync("example.test", 443, dialCap.Token));
        var reachedTheSquatter = squatter.Pending();
        RestoreCarrier(rig);
        await PollAsync(rig, 1);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        await using var afterwards = await lanExit!.DialAsync("example.test", 443, dialCap.Token);

        // Assert
        Assert.IsType<IOException>(whileStopped);
        Assert.False(reachedTheSquatter);
        Assert.NotEqual(stoppedPort, program.Port);
        Assert.NotNull(afterwards);
    }

    [Fact]
    public void ADeadlineThatWasDisarmed_DoesNotStopAnything()
    {
        // Arrange
        var state = new VpnState();
        using var deadline = new CancellationTokenSource();
        var stops = 0;
        state.TryArmReattachDeadline(deadline);
        state.DisarmReattachDeadline();

        // Act
        var fired = state.TryFireReattachDeadline(deadline, () => stops++);

        // Assert
        Assert.False(fired);
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task ADisarmFromInsideTheStop_WaitsForIt_AndAFreshDeadlineCanBeArmed()
    {
        // Arrange
        var state = new VpnState();
        var deadline = new CancellationTokenSource();
        state.TryArmReattachDeadline(deadline);
        var order = new List<string>();
        Task? disarm = null;

        // Act
        state.TryFireReattachDeadline(deadline, () =>
        {
            disarm = Task.Run(() =>
            {
                state.DisarmReattachDeadline();
                lock (order)
                {
                    order.Add("disarmed");
                }
            });
            // The disarm cannot finish while the stop runs, however long it is given.
            disarm.Wait(TimeSpan.FromMilliseconds(200));
            lock (order)
            {
                order.Add("stopped");
            }
        });
        await disarm!.WaitAsync(Cap);
        using var next = new CancellationTokenSource();
        var armedAgain = state.TryArmReattachDeadline(next);

        // Assert
        Assert.Equal(["stopped", "disarmed"], order);
        Assert.True(armedAgain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoStopFollowsOnceTheExitHasAttachedAgainOrVpnIsOff(bool turnedOff)
    {
        // Arrange
        var (rig, restart) = await AttachedExitAsync();
        using var owned = rig;
        var tunnel = new TunnelRunning(rig);
        await RestartOnceAsync(rig, restart);
        if (turnedOff)
        {
            await rig.Sut.SetEnabledAsync(false);
        }

        var runningBefore = tunnel.Value;

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter * 2);

        // Assert
        Assert.Equal(runningBefore, tunnel.Value);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task EndToEnd_AStopThenARecoveryThenASecondExit_StopsAndRecoversAgain()
    {
        // Arrange
        using var program = new LoopbackProgram();
        using var rig = new Rig(_fixture, ownRoute: port => new WireProxyDialer(port));
        rig.Tunnel.SetupGet(t => t.HttpPort).Returns(() => program.Port);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string _, int _, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                program.Start();
                return Task.CompletedTask;
            });
        rig.Tunnel.Setup(t => t.StopAsync()).Returns(() =>
        {
            program.Dispose();
            return Task.CompletedTask;
        });
        IVpnDialer? lanExit = null;
        rig.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((IVpnDialer dialer, string _, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lanExit = dialer;
                return Task.FromResult(new VpnExitBinding("192.0.2.20", 48732, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
            });
        var restart = HoldRestarts(rig);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        FailCarrier(rig);
        await RestartOnceAsync(rig, restart);
        await PollAsync(rig, 4);
        RestoreCarrier(rig);
        await PollAsync(rig, 1);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        using var dialCap = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        FailCarrier(rig);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        await WaitForAsync(() => !rig.Sut.IsTunnelRestartRunning);
        await PollAsync(rig, 4);
        var whileStoppedAgain = await Record.ExceptionAsync(() => lanExit!.DialAsync("example.test", 443, dialCap.Token));
        var blockedAgain = rig.Transport.CurrentDialer;
        RestoreCarrier(rig);
        await PollAsync(rig, 1);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        await using var afterwards = await lanExit!.DialAsync("example.test", 443, dialCap.Token);

        // Assert
        Assert.IsType<IOException>(whileStoppedAgain);
        Assert.Same(FailClosedDialer.Instance, blockedAgain);
        Assert.True(rig.Service.Current!.ExitReady);
        Assert.NotNull(afterwards);
    }

    // ---- Client#444: the same stop when no tunnel restarts --------------------------------------

    /// <summary>A rig whose first turn-on cannot attach: the carrier to local-service does not open.</summary>
    private async Task<(Rig Rig, TunnelRunning Tunnel)> FailedTurnOnAsync(Action<Rig>? fail = null)
    {
        var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        var tunnel = new TunnelRunning(rig);
        (fail ?? FailCarrier)(rig);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        return (rig, tunnel);
    }

    /// <summary>An attached, ready exit with its tunnel watched and no restart.</summary>
    private async Task<(Rig Rig, TunnelRunning Tunnel)> RunningExitAsync()
    {
        var (rig, _) = await AttachedExitAsync();
        var tunnel = new TunnelRunning(rig);
        FollowCarrier(rig);
        return (rig, tunnel);
    }

    /// <summary>The carrier to local-service drops and will not reopen.</summary>
    private void LoseCarrier(Rig rig)
    {
        FailCarrier(rig);
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(false);
        rig.Service.Current = rig.Service.Current! with { ExitReady = false };
    }

    private static void ReconnectCarrier(Rig rig)
    {
        RestoreCarrier(rig);
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAttachThatFailsAtTurnOn_StopsTheTunnelBeforeTheClaimIsReleased(bool enableFails)
    {
        // Arrange
        var failure = _fixture.Create<string>();

        // Act
        var (rig, tunnel) = await FailedTurnOnAsync(r =>
        {
            if (enableFails)
            {
                r.Service.EnableFailure = new InvalidOperationException(failure);
            }
            else
            {
                FailCarrier(r);
            }
        });
        using var owned = rig;

        // Assert
        Assert.False(tunnel.Value);
        Assert.True(rig.Service.Disables > 0);
        Assert.True(rig.Sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.StartsWith("VPN is on. This device could not join local-service", rig.Sut.Status);
    }

    [Fact]
    public async Task AFailedTurnOn_HasNoTunnelRunningWhenTheClaimIsReleased()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var tunnel = new TunnelRunning(rig);
        FailCarrier(rig);
        bool? runningAtRelease = null;
        rig.Service.OnRelease = () => runningAtRelease = tunnel.Value;

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Assert
        Assert.False(runningAtRelease);
    }

    [Fact]
    public async Task AFailedTurnOn_JoinsAtALaterPoll_StartingTheTunnelAfterTheClaimAndBeforeReady()
    {
        // Arrange
        var (rig, _) = await FailedTurnOnAsync();
        using var owned = rig;
        VpnSnapshot? claimAtStart = null;
        var tunnel = new TunnelRunning(rig, () => claimAtStart = rig.Service.Current);
        RestoreCarrier(rig);

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.True(claimAtStart!.Enabled);
        Assert.False(claimAtStart.ExitReady);
        Assert.True(rig.Service.Current!.ExitReady);
        Assert.Equal(1, tunnel.Starts);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AFailedTurnOn_SentToTheBackground_ReleasesNobodyElsesClaim()
    {
        // Arrange
        var (rig, _) = await FailedTurnOnAsync();
        using var owned = rig;
        rig.Service.Current = AnotherDevicesExit();
        var disables = rig.Service.Disables;

        // Act
        await rig.Sut.SetForegroundAsync(false);

        // Assert
        Assert.Equal(disables, rig.Service.Disables);
        Assert.True(rig.Service.Current!.Enabled);
    }

    [Fact]
    public async Task ALostCarrierThatWillNotReconnect_StopsTheTunnelWhenTheStopIsDue_WithNoRestart()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        LoseCarrier(rig);

        // Act
        await PollAsync(rig, 3);
        var runningBeforeDue = tunnel.Value;
        await PollAsync(rig, 3);

        // Assert
        Assert.True(runningBeforeDue);
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal(0, tunnel.Starts);
    }

    [Fact]
    public async Task ALostCarrierThatReconnectsInTime_NeverStopsTheTunnel()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        LoseCarrier(rig);
        await PollAsync(rig, 2);
        ReconnectCarrier(rig);

        // Act
        await PollAsync(rig, 12);

        // Assert
        Assert.True(tunnel.Value);
        Assert.Equal(0, tunnel.Starts);
        Assert.True(rig.Service.Current!.ExitReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALocalServiceThatStopsAnsweringWithNoRestart_StopsTheTunnel_AndItsReturnStartsItAgain(bool carrierStillUp)
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(carrierStillUp);
        rig.Service.GetFailure = VpnLocalServiceReachability.MarkUnreachable(new HttpRequestException(_fixture.Create<string>()));

        // Act
        await PollAsync(rig, 6);
        var runningWhileGone = tunnel.Value;
        rig.Service.GetFailure = null;
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        await PollAsync(rig, 2);

        // Assert
        Assert.False(runningWhileGone);
        Assert.True(tunnel.Value);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AClaimReadThatNeverAnswers_StopsTheTunnelWhenTheStopIsDue()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Service.GetHold = read;
        var poll = rig.Sut.RefreshAsync();
        await rig.Service.GetHeld.Task.WaitAsync(Cap);

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter);
        var runningWhileStuck = tunnel.Value;
        rig.Service.GetHold = null;
        read.SetResult();
        await poll;

        // Assert
        Assert.False(runningWhileStuck);
    }

    [Fact]
    public async Task ARefusedReadWhileTheCarrierIsUp_LeavesTheTunnelRunning()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        rig.Service.GetFailure = new InvalidOperationException(_fixture.Create<string>());

        // Act
        await PollAsync(rig, 12);

        // Assert
        Assert.True(tunnel.Value);
    }

    [Fact]
    public async Task AHealthyExit_IsNeverStopped()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;

        // Act
        await PollAsync(rig, 24);
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter * 3);

        // Assert
        Assert.True(tunnel.Value);
        Assert.Equal(0, tunnel.Starts);
    }

    [Fact]
    public async Task AClaimThatWasNotReadyBeforeTheTunnelExited_IsCountedFromWhenItWasSeen()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        LoseCarrier(rig);
        await PollAsync(rig, 3);
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);

        // Act
        rig.Time.Advance(VpnCarrierLifecycle.ReattachStopAfter - (PollStep * 2));

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AReleasedClaim_StopsTheTunnelBeforeItIsAskedForAgain()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        bool? runningAtEnable = null;
        rig.Service.OnEnable = () => runningAtEnable = tunnel.Value;

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(runningAtEnable);
        Assert.True(tunnel.Value);
        Assert.True(rig.Service.Current!.ExitReady);
    }

    [Fact]
    public async Task AnotherDevicesClaimThatIsNotReady_StopsThisTunnelWithNoRestart()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        rig.Service.Current = AnotherDevicesExit() with { ExitReady = false };

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AClaimWithNoListenDetailsThatCannotBeTakenBack_StopsTheTunnelWhenTheStopIsDue()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        rig.Service.Current = new VpnSnapshot(true, true, false, "Blue Heron", "192.0.2.10:51820", null, null, "their-token");

        // Act
        await PollAsync(rig, 2);
        var runningBeforeDue = tunnel.Value;
        await PollAsync(rig, 4);

        // Assert
        Assert.True(runningBeforeDue);
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEnableThatAppliesButIsNeverAnswered_IsTakenBack(bool keepsKey)
    {
        // Arrange — local-service holds a claim with a token this device never heard.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory, keepsKey: keepsKey);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        var tunnel = new TunnelRunning(rig);
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        rig.Service.EnableAnswerLost = new HttpRequestException(_fixture.Create<string>());

        // Act
        await PollAsync(rig, 3);

        // Assert
        Assert.True(rig.Service.Current!.ExitReady);
        Assert.True(tunnel.Value);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Theory]
    [Trait("Protocol", "CLI-IND-01")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedRead_DoesNotEndAStopThatWasAlreadyDue(bool claimReadNotReady)
    {
        // Arrange — an earlier poll could not confirm the claim.
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        if (claimReadNotReady)
        {
            LoseCarrier(rig);
        }
        else
        {
            rig.Service.GetFailure = VpnLocalServiceReachability.MarkUnreachable(new HttpRequestException(_fixture.Create<string>()));
        }

        await PollAsync(rig, 2);
        rig.Carrier.SetupGet(c => c.IsConnected).Returns(true);
        rig.Service.GetFailure = new InvalidOperationException(_fixture.Create<string>());

        // Act
        await PollAsync(rig, 4);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    [Trait("Protocol", "CLI-KEY-04")]
    public async Task AFocusedKeyHolderThatCannotTakeAnotherDevicesClaimBack_StopsAtOnce()
    {
        // Arrange
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory, keepsKey: true);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        var tunnel = new TunnelRunning(rig);
        rig.Service.Current = AnotherDevicesExit();
        rig.Service.EnableFailure = new InvalidOperationException(_fixture.Create<string>());

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AFailedTurnOn_KeepsSayingItsTunnelIsStopped_WhateverTheSelfTestWouldReport()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        FailCarrier(rig);
        rig.Service.SelfTestAnswer = new VpnSelfTestReport(
            false, true, "proxy.open", _fixture.Create<string>(), null, null, null, null, Array.Empty<VpnSelfTestHop>());

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Assert
        Assert.StartsWith("VPN is on. This device could not join local-service", rig.Sut.Status);
    }

    [Fact]
    public async Task ASelfTestLineAboutAStoppedTunnel_IsDroppedOnceTheExitJoins()
    {
        // Arrange
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        FailCarrier(rig);
        rig.Service.SelfTestAnswer = new VpnSelfTestReport(
            false, true, "proxy.open", _fixture.Create<string>(), null, null, null, null, Array.Empty<VpnSelfTestHop>());
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        RestoreCarrier(rig);

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status);
    }

    [Fact]
    public async Task AnOldProfileRefusal_DoesNotHideALaterTunnelThatWillNotStart()
    {
        // Arrange
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        rig.Service.StoreFailure = new VpnProfileRefusedException(_fixture.Create<string>());
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.StoreFailure = null;
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.StartsWith("VPN is on. This device's VPN tunnel would not start", rig.Sut.Status);
        Assert.Null(rig.Sut.ProfileRefusalText);
    }

    // ---- Client#453: an answered error is a failed attach; nothing answered is not --------------

    private Exception AnsweredError(int kind) => VpnLocalServiceReachability.MarkAnswered<Exception>(kind switch
    {
        0 => new InvalidOperationException(_fixture.Create<string>()),
        1 => new VpnAuthException(_fixture.Create<string>()),
        _ => new HttpRequestException(_fixture.Create<string>()),
    });

    private Exception NothingAnswered() =>
        VpnLocalServiceReachability.MarkUnreachable(new HttpRequestException(_fixture.Create<string>()));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TurnOn_AgainstALocalServiceThatAnswersWithAnError_StopsTheTunnel(int kind)
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(kind);

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Assert
        Assert.False(tunnel.Value);
        Assert.True(rig.Sut.Enabled);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.StartsWith("VPN is on. This device could not join local-service", rig.Sut.Status);
    }

    [Fact]
    public async Task TurnOn_WhenNothingAnswers_RunsTheTunnelAlone()
    {
        // Arrange
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = NothingAnswered();

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await PollAsync(rig, 6);

        // Assert
        Assert.True(tunnel.Value);
        Assert.Equal("VPN is on (this device).", rig.Sut.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStandaloneDeviceThatGetsAnAnsweredError_StopsTheTunnel_AndJoinsOnceAccepted(bool atTheSecondRead)
    {
        // Arrange — running alone because nothing answered.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = NothingAnswered();
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = null;
        if (atTheSecondRead)
        {
            rig.Service.FailGetsAfter = rig.Service.Gets + 1;
            rig.Service.LaterGetFailure = AnsweredError(2);
        }
        else
        {
            rig.Service.GetFailure = AnsweredError(0);
        }

        // Act
        await PollAsync(rig, 1);
        var runningAfterTheError = tunnel.Value;
        rig.Service.GetFailure = null;
        rig.Service.FailGetsAfter = null;
        await PollAsync(rig, 1);

        // Assert
        Assert.False(runningAfterTheError);
        Assert.True(tunnel.Value);
        Assert.True(rig.Service.Current!.ExitReady);
    }

    [Fact]
    public async Task ReturningToTheFront_ToAnAnsweredError_DoesNotLeaveTheTunnelRunning()
    {
        // Arrange
        var (rig, tunnel) = await RunningExitAsync();
        using var owned = rig;
        await rig.Sut.SetForegroundAsync(false);
        rig.Service.GetFailure = AnsweredError(0);

        // Act
        await rig.Sut.SetForegroundAsync(true);

        // Assert
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task ADeviceThatNeverJoined_RunsAloneAgain_WhenNothingAnswersAfterAnAnsweredError()
    {
        // Arrange
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = NothingAnswered();

        // Act
        await PollAsync(rig, 2);

        // Assert
        Assert.True(tunnel.Value);
        Assert.NotSame(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.Equal("VPN is on (this device).", rig.Sut.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithNoToken_AStoppedDeviceRunsAlone_OnlyWhenNothingAnswersWithoutOne(bool somethingAnswers)
    {
        // Arrange: stopped by an answered error; after that no token can be had, so no read is ever sent.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = new InvalidOperationException("Not signed in.");
        rig.Service.Answers = somethingAnswers;

        // Act
        await PollAsync(rig, 2);

        // Assert
        Assert.Equal(!somethingAnswers, tunnel.Value);
        Assert.Equal(somethingAnswers, ReferenceEquals(FailClosedDialer.Instance, rig.Transport.CurrentDialer));
    }

    [Fact]
    public async Task UseVpnOff_WhileTheSecondReadHangs_DoesNotWaitForIt()
    {
        // Arrange: stopped, and every read hangs: one poll has been cut short and the next is on its second read.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = null;
        rig.Service.SlowGet = (TimeSpan.FromHours(1), rig.Time);
        await SlowPollAsync(rig);
        var gets = rig.Service.Gets;
        rig.Time.Advance(PollStep);
        var poll = rig.Sut.RefreshAsync();
        for (var second = 0; second < 60 && rig.Service.Gets < gets + 2; second++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        var readingTwice = rig.Service.Gets >= gets + 2 && !poll.IsCompleted;
        rig.Service.SlowGet = null;

        // Act
        await rig.Sut.SetEnabledAsync(false).WaitAsync(Cap);
        await poll.WaitAsync(Cap);

        // Assert
        Assert.True(readingTwice);
        Assert.False(rig.Sut.Enabled);
        Assert.False(tunnel.Value);
    }

    [Theory]
    [InlineData(true)] // a slow answer
    [InlineData(false)] // the ask itself goes wrong
    public async Task WithNoToken_ALocalServiceThatIsNotKnownToBeAbsent_LeavesTheDeviceBlocked(bool slow)
    {
        // Arrange: stopped; no token can be had, and asking without one takes longer than a poll allows, or fails.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = new InvalidOperationException("Not signed in.");
        if (slow)
            rig.Service.SlowAsk = (TimeSpan.FromSeconds(7), rig.Time);
        else
            rig.Service.AskFailure = new InvalidOperationException("discovery failed");

        // Act
        for (var poll = 0; poll < 3; poll++)
            await SlowPollAsync(rig);

        // Assert
        Assert.NotEqual(0, rig.Service.Asks);
        Assert.False(tunnel.Value);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task LeavingTheApp_WhileTheSecondReadHangs_DoesNotWaitForIt()
    {
        // Arrange: stopped, and every read hangs: one poll has been cut short and the next is on its second read.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = null;
        rig.Service.SlowGet = (TimeSpan.FromHours(1), rig.Time);
        await SlowPollAsync(rig);
        var gets = rig.Service.Gets;
        rig.Time.Advance(PollStep);
        var poll = rig.Sut.RefreshAsync();
        for (var second = 0; second < 60 && rig.Service.Gets < gets + 2; second++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        var readingTwice = rig.Service.Gets >= gets + 2 && !poll.IsCompleted;
        rig.Service.SlowGet = null;

        // Act
        await rig.Sut.SetForegroundAsync(false).WaitAsync(Cap);
        await poll.WaitAsync(Cap);

        // Assert
        Assert.True(readingTwice);
        Assert.Same(FailClosedDialer.Instance, rig.Transport.CurrentDialer);
        Assert.False(tunnel.Value);
    }

    private static async Task SlowPollAsync(Rig rig)
    {
        rig.Time.Advance(PollStep);
        var poll = rig.Sut.RefreshAsync();
        for (var second = 0; second < 60 && !poll.IsCompleted; second++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(poll, Task.Delay(20));
        }

        await poll.WaitAsync(Cap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatOutlastsItsBudget_RejoinsWhenTheSecondReadAnswers_AndElseRunsAlone(bool serviceIsThere)
    {
        // Arrange — stopped by an answered error; after that each read is slower than the poll's budget for it.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        var tunnel = new TunnelRunning(rig);
        rig.Service.GetFailure = AnsweredError(0);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.GetFailure = serviceIsThere ? null : NothingAnswered();
        rig.Service.SlowGet = (TimeSpan.FromSeconds(7), rig.Time);

        // Act
        await SlowPollAsync(rig);
        await SlowPollAsync(rig);

        // Assert
        Assert.True(tunnel.Value);
        Assert.Equal(serviceIsThere, rig.Sut.State.AttachedToLocalService);
    }

    [Fact]
    public async Task AClaimThatChangesHandsBeforeTheTakeoverRetry_IsNotTakenOver()
    {
        // Arrange — an enable whose answer was lost left a claim with a token this device never heard.
        using var rig = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        rig.Service.EnableAnswerLost = new HttpRequestException(_fixture.Create<string>());
        await PollAsync(rig, 1);
        rig.Service.OnEnable = () => rig.Service.Current = AnotherDevicesExit();

        // Act
        await PollAsync(rig, 1);

        // Assert
        Assert.Equal(0, rig.Service.TakeoverEnables);
        Assert.Equal("their-token", rig.Service.Current!.TunnelToken);
    }

    /// <summary>The household rule: the device local-service does not answer properly gives way to one it accepts.</summary>
    [Fact]
    public async Task ASecondDevice_NeverStartsWhileAFirstThatGotAnAnsweredErrorIsRunning()
    {
        // Arrange
        using var first = new Rig(_fixture);
        var firstTunnel = new TunnelRunning(first);
        var other = AutoMoqFixture.Create();
        using var second = new Rig(other, service: first.Service, time: first.Time, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(other).Factory);
        second.Exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns("192.0.2.21");
        second.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.21", 48733, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        bool? firstRunningAtTakeover = null;
        var secondTunnel = new TunnelRunning(second, () => firstRunningAtTakeover ??= firstTunnel.Value);
        first.Service.GetFailure = AnsweredError(1);
        await first.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        first.Service.GetFailure = null;

        // Act
        await second.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Assert
        Assert.Equal(1, secondTunnel.Starts);
        Assert.False(firstRunningAtTakeover);
        Assert.False(firstTunnel.Value);
    }

    /// <summary>
    /// The household rule: a second device gets the claim only once the first one's tunnel is stopped.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondDevice_NeverStartsWhileAFirstThatCannotHoldAReadyClaimIsRunning(bool failsAtTurnOn)
    {
        // Arrange
        var first = new Rig(_fixture, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(_fixture).Factory);
        using var ownedFirst = first;
        first.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        var firstTunnel = new TunnelRunning(first);
        first.Service.ReleaseGoneOwnersBy(first.Time);
        if (failsAtTurnOn)
        {
            FailCarrier(first);
        }

        var other = AutoMoqFixture.Create(); // its own mocks: its own tunnel, carrier and LAN exit
        using var second = new Rig(other, service: first.Service, time: first.Time, ownRoute: new VpnCoordinatorScenarioTests.OwnRoute(other).Factory);
        second.Exit.Setup(e => e.SelectHost(It.IsAny<string>())).Returns("192.0.2.21");
        second.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VpnExitBinding("192.0.2.21", 48733, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        second.Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        first.Sut.RemoteDialerFactory = second.Sut.RemoteDialerFactory = (_, _, _) => AutoMoqFixture.Create().GetMock<IVpnDialer>().Object;
        first.Service.ServedProfile = VpnCoordinatorScenarioTests.Conf();
        bool? firstRunningAtTakeover = null;
        var secondTunnel = new TunnelRunning(second, () => firstRunningAtTakeover ??= firstTunnel.Value);

        await first.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await second.Sut.SetEnabledAsync(true);
        if (!failsAtTurnOn)
        {
            FollowCarrier(first);
            LoseCarrier(first);
        }

        // Act
        for (var i = 0; i < 16; i++)
        {
            first.Time.Advance(PollStep);
            await second.Sut.RefreshAsync();
            await first.Sut.RefreshAsync();
        }

        // Assert
        Assert.Equal(1, secondTunnel.Starts);
        Assert.False(firstRunningAtTakeover);
        Assert.False(firstTunnel.Value);
        Assert.True(first.Sut.UsesRemoteExit);
    }

    [Fact]
    public async Task EndToEnd_ALostCarrierStopsTheLanExit_AndTheReturnDialsTheNewProgram()
    {
        // Arrange
        using var program = new LoopbackProgram();
        using var rig = new Rig(_fixture, ownRoute: port => new WireProxyDialer(port));
        rig.Tunnel.SetupGet(t => t.HttpPort).Returns(() => program.Port);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                program.Start();
                return Task.CompletedTask;
            });
        rig.Tunnel.Setup(t => t.StopAsync()).Returns(() =>
        {
            program.Dispose();
            return Task.CompletedTask;
        });
        rig.Carrier.Setup(c => c.Serves(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>())).Returns(true);
        IVpnDialer? lanExit = null;
        rig.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IVpnDialer, string, CancellationToken>((dialer, _, _) => lanExit = dialer)
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        LoseCarrier(rig);
        await PollAsync(rig, 6);
        using var dialCap = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        var whileStopped = await Record.ExceptionAsync(() => lanExit!.DialAsync("example.test", 443, dialCap.Token));
        ReconnectCarrier(rig);
        await PollAsync(rig, 1);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        await using var afterwards = await lanExit!.DialAsync("example.test", 443, dialCap.Token);

        // Assert
        Assert.IsType<IOException>(whileStopped);
        Assert.NotNull(afterwards);
    }

    // ---- end to end: the real WireProxyDialer over a loopback stand-in for the tunnel program ----------

    [Fact]
    public async Task EndToEnd_AnExitDuringTurnOn_SendsNothingToTheProgramThatTakesItsPort()
    {
        // Arrange
        using var program = new LoopbackProgram();
        using var rig = new Rig(_fixture, ownRoute: port => new WireProxyDialer(port));
        rig.Tunnel.SetupGet(t => t.HttpPort).Returns(() => program.Port);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                program.Start();
                return Task.CompletedTask;
            });
        IVpnDialer? lanExit = null;
        rig.Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IVpnDialer, string, CancellationToken>((dialer, _, _) => lanExit = dialer)
            .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
        TcpListener? squatter = null;
        var restart = HoldRestarts(rig);
        rig.Service.OnEnable = () =>
        {
            if (squatter is null)
            {
                // Let the route check reach the living program first, so only traffic sent after the exit counts.
                SpinWait.SpinUntil(() => rig.Sut.IsRouteVerified, Cap);
                squatter = program.ExitButKeepThePort();
                rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
            }
        };

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        // A dial that wrongly reaches the other program is never answered; cap it so that fails, not hangs.
        using var dialCap = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fromThisDevice = await Record.ExceptionAsync(() =>
            rig.Transport.CurrentDialer!.DialAsync("example.test", 443, dialCap.Token));
        var fromTheLan = await Record.ExceptionAsync(() =>
            lanExit!.DialAsync("example.test", 443, dialCap.Token));
        var reachedTheSquatter = squatter!.Pending();
        restart.SetResult();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.IsType<IOException>(fromThisDevice);
        Assert.IsType<IOException>(fromTheLan);
        Assert.False(reachedTheSquatter);
        Assert.Equal(program.Port, Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer).HttpPort);
    }

    /// <summary>The tunnel program's HTTP listener on loopback: it accepts every CONNECT. No packet leaves the machine.</summary>
    private sealed class LoopbackProgram : IDisposable
    {
        private readonly List<TcpListener> _listeners = [];
        private CancellationTokenSource _running = new();
        private Task _accepting = Task.CompletedTask;

        public int Port { get; private set; }

        public void Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _listeners.Add(listener);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var running = _running = new CancellationTokenSource();
            _accepting = Task.Run(() => AcceptAsync(listener, running.Token));
        }

        /// <summary>
        /// The program stops serving and its port is someone else's: the returned listener never
        /// answers, and <see cref="TcpListener.Pending"/> tells whether anything reached it. The
        /// port is never released, so nothing else on this machine can take it first (Client#497).
        /// </summary>
        public TcpListener? ExitButKeepThePort()
        {
            _running.Cancel();
            _accepting.GetAwaiter().GetResult();
            return _listeners.Count > 0 ? _listeners[^1] : null;
        }

        public void Dispose()
        {
            _running.Cancel();
            _listeners.ForEach(l => l.Stop());
        }

        private static async Task AcceptAsync(TcpListener listener, CancellationToken stopped)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(stopped);
                    await using var stream = client.GetStream();
                    var buffer = new byte[1024];
                    await stream.ReadAtLeastAsync(buffer, 4, throwOnEndOfStream: false, stopped);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), stopped);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException
                or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        }
    }
}
