using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
/// Client#436: the tunnel program exits while something else is still starting VPN. The exit is acted on,
/// traffic stays blocked until a tunnel runs again, and VPN is never reported on for a dead tunnel.
/// The restart's backoff is real time (1 s, then 2 s).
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
    public async Task AnExitDuringTheFirstTurnOn_LeavesTrafficBlockedAndVpnNotReportedOn(bool noLocalService)
    {
        // Arrange
        var route = new VpnCoordinatorScenarioTests.OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        rig.Service.Down = noLocalService;
        var starts = CountStarts(rig, 1);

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

        // Act
        rig.Service.Current = new VpnSnapshot(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);
        await rig.Sut.RefreshAsync();
        var afterTakeover = rig.Sut.ConnectionState;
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
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());

        // Act
        await rig.Sut.SetEnabledAsync(false);
        await Task.Delay(1500);

        // Assert
        Assert.Equal(1, starts());
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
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
        rig.Service.OnEnable = () =>
        {
            if (squatter is null)
            {
                // Let the route check reach the living program first, so only traffic sent after the exit counts.
                SpinWait.SpinUntil(() => rig.Sut.IsRouteVerified, Cap);
                squatter = program.ExitAndLoseThePort();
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
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        squatter.Stop();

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

        public int Port { get; private set; }

        public void Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _listeners.Add(listener);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptAsync(listener));
        }

        /// <summary>Stops listening and hands the same port to another listener.</summary>
        public TcpListener ExitAndLoseThePort()
        {
            _listeners[^1].Stop();
            var other = new TcpListener(IPAddress.Loopback, Port);
            other.Start();
            return other;
        }

        public void Dispose() => _listeners.ForEach(l => l.Stop());

        private static async Task AcceptAsync(TcpListener listener)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    var buffer = new byte[1024];
                    await stream.ReadAtLeastAsync(buffer, 4, throwOnEndOfStream: false);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"));
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        }
    }
}
