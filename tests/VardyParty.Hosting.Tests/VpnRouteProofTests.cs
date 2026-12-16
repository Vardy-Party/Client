using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Installing this device's own tunnel route resets the route proof. The coordinator then probes
/// the route it just installed, so the chip does not wait for an unrelated app connection (on an
/// idle TV that was the next minute's fixtures poll, 26 to 54 s). The dial in every test here is a
/// mock; where a test asserts the traffic-check address it asserts the production constant.
/// </summary>
public sealed class VpnRouteProofTests
{
    private const int Port = 25345;

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private VpnCoordinator CreateSut(
        Func<int, IVpnDialer> ownRoute,
        out VpnClientTransport transport,
        ILogger<VpnCoordinator>? logger = null)
    {
        transport = new VpnClientTransport();
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.SetupGet(t => t.HttpPort).Returns(Port);
        var sut = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            logger: logger ?? NullLogger<VpnCoordinator>.Instance,
            transport: transport,
            ownRouteDialerFactory: ownRoute)
        {
            RouteProbeBackoff = TimeSpan.Zero,
        };
        sut._activeLocalTunnelPort = Port;
        sut.SetEnabledFlag(true, "this device's tunnel is up");
        return sut;
    }

    private VpnCoordinator CreateSut(Mock<IVpnDialer> dialer, out VpnClientTransport transport, ILogger<VpnCoordinator>? logger = null) =>
        CreateSut(_ => dialer.Object, out transport, logger);

    /// <summary>A dialer mock of its own (a second fixture, because one fixture freezes one mock per type).</summary>
    private static Mock<IVpnDialer> NewDialer() => AutoMoqFixture.Create().GetMock<IVpnDialer>();

    private static Mock<IVpnDialer> ReachableDialer()
    {
        var dialer = NewDialer();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream());
        return dialer;
    }

    private static Mock<IVpnDialer> UnreachableDialer(Exception failure)
    {
        var dialer = NewDialer();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        return dialer;
    }

    /// <summary>A dialer whose connect waits until the test releases it; <c>Dialed</c> completes when a dial starts.</summary>
    private static (Mock<IVpnDialer> Dialer, TaskCompletionSource Dialed, TaskCompletionSource Release) GatedDialer()
    {
        var dialed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialer = NewDialer();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                dialed.TrySetResult();
                await release.Task;
                return new MemoryStream();
            });
        return (dialer, dialed, release);
    }

    // ---- unit ---------------------------------------------------------------------------

    [Fact]
    public async Task UseOwnTunnelRoute_WhenTheProbeDialSucceeds_MarksTheRouteVerified()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.True(sut.IsRouteVerified);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_DialsTheTrafficCheckAddressThroughTheInstalledDialer()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out var transport);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Same(dialer.Object, transport.CurrentDialer);
        dialer.Verify(
            d => d.DialAsync(VpnCoordinator.TrafficCheckHost, VpnCoordinator.TrafficCheckPort, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenEveryProbeAttemptFails_LeavesTheRouteUnverifiedAfterTheBoundedRetries()
    {
        // Arrange
        var dialer = UnreachableDialer(new IOException("connection refused"));
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.False(sut.IsRouteVerified);
        dialer.Verify(
            d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(VpnCoordinator.RouteProbeAttempts));
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenAnEarlyAttemptFailsAndALaterOneSucceeds_MarksTheRouteVerified()
    {
        // Arrange
        var attempts = 0;
        var dialer = NewDialer();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException<Stream>(new IOException("handshake still in progress"))
                : Task.FromResult<Stream>(new MemoryStream()));
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenEveryProbeAttemptFails_LogsOneCleanedWarningWithoutTheRawException()
    {
        // Arrange
        var logger = new CapturingLogger();
        var dialer = UnreachableDialer(new IOException("Mullvad endpoint refused the connection"));
        var sut = CreateSut(dialer, out _, logger);

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        var warning = Assert.Single(logger.Warnings, w => w.Contains("traffic check", StringComparison.Ordinal));
        Assert.Contains("failed after 3 attempts", warning, StringComparison.Ordinal);
        Assert.Contains("IOException: VPN endpoint refused the connection", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("mullvad", warning, StringComparison.OrdinalIgnoreCase);
        Assert.All(logger.Exceptions, e => Assert.Null(e));
    }

    [Fact]
    public async Task UseOwnTunnelRoute_WhenTheProbeDialFails_DoesNotLatchAConnectFault()
    {
        // Arrange
        var dialer = UnreachableDialer(new IOException("connection refused"));
        var sut = CreateSut(dialer, out _);

        // Act
        await sut.UseOwnTunnelRoute(Port);
        sut.MarkRouteVerified();

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
    }

    [Fact]
    public void UseRoute_ReturnsTheGenerationItCreated_SoEveryInstallGetsItsOwn()
    {
        // Arrange
        var sut = CreateSut(ReachableDialer(), out _);

        // Act
        var first = sut.UseRoute(ReachableDialer().Object);
        var second = sut.UseRoute(ReachableDialer().Object);

        // Assert
        Assert.True(second > first);
    }

    [Fact]
    public async Task ReplacingTheRoute_CancelsTheProbeOfTheRouteItReplaced_SoItDoesNotHoldASocket()
    {
        // Arrange
        CancellationToken dialToken = default;
        var dialed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialer = NewDialer();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int _, CancellationToken token) =>
            {
                dialToken = token;
                dialed.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new MemoryStream();
            });
        var sut = CreateSut(dialer, out _);
        var probe = sut.UseOwnTunnelRoute(Port);
        await dialed.Task;

        // Act
        sut.UseRoute(ReachableDialer().Object);
        await probe.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(dialToken.IsCancellationRequested);
        Assert.False(sut.IsRouteVerified);
    }

    // ---- business rule ------------------------------------------------------------------

    [Fact]
    public async Task ConnectedMeansTrafficWasProvenThroughTheInstalledRoute_WithoutWaitingForAnUnrelatedAppConnection()
    {
        // Arrange
        var dialer = ReachableDialer();
        var sut = CreateSut(dialer, out var transport);
        var appDials = 0;
        transport.ConnectSucceeded += () => appDials++;

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
        Assert.Equal(0, appDials);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProofTakenOnARouteReplacedByAnotherRealRoute()
    {
        // Arrange
        var (dialer, dialed, release) = GatedDialer();
        var other = ReachableDialer();
        var sut = CreateSut(dialer, out _);
        var probe = sut.UseOwnTunnelRoute(Port);
        await dialed.Task;

        // Act
        sut.UseRoute(other.Object);
        release.SetResult();
        await probe;

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.False(sut.IsRouteVerified);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProofTakenOnARouteReplacedByASecondInstallOnTheSamePort()
    {
        // Arrange
        var first = GatedDialer();
        var second = GatedDialer();
        var dialers = new Queue<Mock<IVpnDialer>>([first.Dialer, second.Dialer]);
        var sut = CreateSut(_ => dialers.Dequeue().Object, out _);
        var staleProbe = sut.UseOwnTunnelRoute(Port);
        await first.Dialed.Task;
        var currentProbe = sut.UseOwnTunnelRoute(Port);
        await second.Dialed.Task;

        // Act
        first.Release.SetResult();
        await staleProbe;
        var afterTheStaleProof = sut.ConnectionState;
        second.Release.SetResult();
        await currentProbe;

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, afterTheStaleProof);
        Assert.Equal(VpnConnectionState.Connected, sut.ConnectionState);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProofWhenTheRouteIsReplacedWhileItIsBeingInstalled()
    {
        // Arrange
        var installed = ReachableDialer();
        var replacement = ReachableDialer();
        var sut = CreateSut(installed, out var transport);
        var replaced = false;
        transport.Changed += () =>
        {
            if (!replaced)
            {
                replaced = true;
                sut.UseRoute(replacement.Object);
            }
        };

        // Act
        await sut.UseOwnTunnelRoute(Port);

        // Assert
        Assert.True(replaced);
        Assert.Same(replacement.Object, transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
        Assert.False(sut.IsRouteVerified);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProbeThatWasInFlightWhenVpnWasTurnedOffAndOnAgain()
    {
        // Arrange
        var (dialer, dialed, release) = GatedDialer();
        var sut = CreateSut(dialer, out _);
        var probe = sut.UseOwnTunnelRoute(Port);
        await dialed.Task;

        // Act
        await sut.SetEnabledAsync(false);
        var verifiedWhileOff = sut.IsRouteVerified;
        sut._activeLocalTunnelPort = Port;
        sut.SetEnabledFlag(true, "this device's tunnel is up again");
        sut.UseRoute(ReachableDialer().Object);
        release.SetResult();
        await probe;

        // Assert
        Assert.False(verifiedWhileOff);
        Assert.False(sut.IsRouteVerified);
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public async Task ConnectedNeverComesFromAProbeThatFinishesWhileVpnIsOff()
    {
        // Arrange
        var (dialer, dialed, release) = GatedDialer();
        var sut = CreateSut(dialer, out _);
        var probe = sut.UseOwnTunnelRoute(Port);
        await dialed.Task;

        // Act
        await sut.SetEnabledAsync(false);
        release.SetResult();
        await probe;

        // Assert
        Assert.False(sut.IsRouteVerified);
        Assert.Equal(VpnConnectionState.Off, sut.ConnectionState);
    }

    private sealed class CapturingLogger : ILogger<VpnCoordinator>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Text, Exception? Exception)> _entries = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList();
                }
            }
        }

        public IReadOnlyList<Exception?> Exceptions
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Select(e => e.Exception).ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
