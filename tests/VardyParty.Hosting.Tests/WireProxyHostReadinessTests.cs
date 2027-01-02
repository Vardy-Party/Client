using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#430: another program answering on the tunnel's loopback port made a start look ready, and CONNECT
/// requests would then have gone to it. Ready now needs the started program's own output to name the request
/// sent to that port. In each test the listener takes the port after the host has chosen it, as a rival would.
/// </summary>
[Collection(UnansweredLoopbackPort.Collection)]
public sealed class WireProxyHostReadinessTests : IDisposable
{
    /// <summary>For a start that is meant to fail: the shipped wait would only make the test slow.</summary>
    private static readonly TimeSpan NeverReadyWait = TimeSpan.FromSeconds(5);

    /// <summary>Longer than the 5s a start used to get.</summary>
    private static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(7);

    /// <summary>Longer than the two 5s tries a start used to get between them.</summary>
    private static readonly TimeSpan SlowerThanBothOldTries = TimeSpan.FromSeconds(12);

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-ready-test-" + Guid.NewGuid().ToString("N"));
    private readonly TunnelProgramStandIn _program;

    public WireProxyHostReadinessTests()
    {
        Directory.CreateDirectory(_root);
        _program = new TunnelProgramStandIn(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // The killed script can hold its file a moment longer.
        }
    }

    // ---- unit ----

    [Fact(Timeout = 60000)]
    public async Task AnotherListenerOnThePort_EvenOneRepeatingTheRequest_DoesNotMakeTheStartReady()
    {
        // Arrange
        using var sut = new WireProxyHost(NeverReadyWait, _program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);

        // Act
        var error = await Assert.ThrowsAsync<TunnelNotReadyException>(() => starting);

        // Assert
        Assert.Contains("did not become ready", error.Message, StringComparison.Ordinal);
        Assert.NotEmpty(other.Requests);
        Assert.Equal(0, sut.HttpPort);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramThatExitsWhileAnotherListenerAnswers_IsReportedAsStopped()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);

        // Act
        File.WriteAllText(_program.ExitFlag, "");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => starting);

        // Assert
        Assert.StartsWith("The WireGuard tunnel program stopped.", error.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task TheReadinessRequest_IsNewForEveryStartAndNamesNoDestination()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);

        // Act
        var first = await StartAsProgramAsync(sut);
        await sut.StopAsync();
        var second = await StartAsProgramAsync(sut);

        // Assert
        Assert.StartsWith(WireProxyHost.ReadyProbePrefix, first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.EndsWith(" / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n", second, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026/01/02 03:04:05 unsupported protocol: {0}", true)]
    [InlineData("2026/01/02 03:04:05 Health metric request: /{0}", false)]
    [InlineData("2026/01/02 03:04:05 Health metric request: /unsupported protocol: {0}", false)]
    [InlineData("2026/01/02 03:04:05 read request failed: {0}", false)]
    public void OnlyTheProgramsRefusalOfTheMethod_Counts(string format, bool expected)
    {
        // Arrange
        var sut = new WireProxyHost.ReadyProbe(WireProxyHost.ReadyProbePrefix + _fixture.Create<Guid>().ToString("N"));
        var line = string.Format(CultureInfo.InvariantCulture, format, sut.Method);

        // Act
        var observed = sut.Observe(line);

        // Assert
        Assert.Equal(expected, observed);
        Assert.Equal(expected, sut.Seen);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramThatOnlyPrintsTheMethodAsAnInfoPortPath_IsNotReady()
    {
        // Arrange
        using var sut = new WireProxyHost(NeverReadyWait, _program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var listener = await _program.ListenOnTheConfiguredPortAsync(
            asTheProgram: true, says: "Health metric request: /");

        // Act
        var error = await Assert.ThrowsAsync<TunnelNotReadyException>(() => starting);

        // Assert
        Assert.Contains("did not become ready", error.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task ALateExitFromAStoppedRun_LeavesTheCurrentProgramRunningAndWatched()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.ExitedUnexpectedly += () => raised.TrySetResult();
        await StartAsProgramAsync(sut);
        using var stopped = new Process();

        // Act
        sut.OnProcessExited(stopped);
        await Task.Delay(500);
        var portAfterTheLateExit = sut.HttpPort;
        File.WriteAllText(_program.ExitFlag, "");

        // Assert
        Assert.NotEqual(0, portAfterTheLateExit);
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact(Timeout = 30000)]
    public async Task TheStandIn_KeepsServingAfterAConnectionIsReset()
    {
        // Arrange
        var port = await UnansweredLoopbackPort.PickAsync();
        using var listener = new TunnelProgramStandIn.Listener(port, say: null);
        using (var reset = new TcpClient())
        {
            await reset.ConnectAsync(IPAddress.Loopback, port);
            reset.LingerState = new LingerOption(true, 0);
        }

        // Act
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray());
        var read = await client.GetStream().ReadAsync(new byte[64]);

        // Assert
        Assert.True(read > 0);
    }

    [Fact]
    public void TheShippedWaitForTheProgram_IsTwentySeconds()
    {
        // Arrange
        var wait = WireProxyHost.DefaultReadyTimeout;

        // Act
        var seconds = wait.TotalSeconds;

        // Assert
        Assert.Equal(20, seconds);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramSlowerThanFiveSecondsToAnswer_IsStillReady()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        await Task.Delay(SlowStart);

        // Act
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        var error = await Record.ExceptionAsync(() => starting);

        // Assert
        Assert.Null(error);
        Assert.NotEqual(0, sut.HttpPort);
    }

    [Fact]
    public void BothShippedTries_LeaveRoomBeforeAnotherDeviceMayTakeTheExit()
    {
        // Arrange
        var margin = TimeSpan.FromSeconds(5);

        // Act
        var both = WireProxyHost.DefaultReadyTimeout + WireProxyHost.DefaultRetryReadyTimeout;

        // Assert
        Assert.True(both <= VpnCoordinator.StaleClaimGrace - margin, $"Both tries take {both.TotalSeconds}s");
    }

    [Fact(Timeout = 60000)]
    public async Task ASecondTry_WaitsItsOwnShorterTime()
    {
        // Arrange: a first wait far longer than this test may run, and a program that never answers.
        using var sut = new WireProxyHost(
            TimeSpan.FromMinutes(10), _program.Path, workRoot: _root, retryReadyTimeout: TimeSpan.FromSeconds(1));

        // Act
        var error = await Record.ExceptionAsync(
            async () => await sut.RetryStartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None));

        // Assert
        Assert.IsType<TunnelNotReadyException>(error);
    }

    // ---- business rule: a program that is only slow to start does not switch the VPN off ----

    [Fact(Timeout = 60000)]
    public async Task UseVpnWithAProgramSlowToStart_TurnsOnAndRoutesThroughIt()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        await Task.Delay(SlowerThanBothOldTries);

        // Act
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await supplying;

        // Assert
        Assert.True(coordinator.Enabled);
        Assert.IsNotType<FailClosedDialer>(transport.CurrentDialer);
    }

    // ---- business rule: a check that fails never leaves traffic going direct ----

    [Fact(Timeout = 60000)]
    public async Task ARestartAnsweredOnlyByAnotherListener_KeepsTrafficBlocked()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(NeverReadyWait, _program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using (await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true))
        {
            await supplying;
        }

        await coordinator.SetForegroundAsync(false);

        // Act
        var returning = coordinator.SetForegroundAsync(true);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);
        await returning;

        // Assert
        Assert.NotEmpty(other.Requests);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.True(coordinator.Enabled);
        Assert.Equal("VPN is on. Reconnecting (retrying).", coordinator.Status);
    }

    // ---- end to end: a supplied profile, the real host, the coordinator's state ----

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_WhenTheProgramAnswersOnItsPort_TheTunnelIsRouted()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);

        // Act
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await supplying;

        // Assert
        Assert.True(coordinator.Enabled);
        Assert.InRange(tunnel.HttpPort, UnansweredLoopbackPort.First, UnansweredLoopbackPort.Last);
    }

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_AProgramSlowToStart_KeepsTrafficBlockedUntilItAnswers_ThenRoutesThroughIt()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        await Task.Delay(SlowStart);
        var whileStarting = transport.CurrentDialer;

        // Act
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await supplying;

        // Assert
        Assert.IsType<FailClosedDialer>(whileStarting);
        Assert.IsNotType<FailClosedDialer>(transport.CurrentDialer);
        Assert.True(coordinator.Enabled);
        Assert.InRange(tunnel.HttpPort, UnansweredLoopbackPort.First, UnansweredLoopbackPort.Last);
    }

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_WhenOnlyAnotherListenerAnswers_UseVpnDoesNotTurnOn()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(NeverReadyWait, _program.Path, workRoot: _root));
        using var coordinator = Coordinator(tunnel, new VpnClientTransport());

        // Act
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);
        var error = await Record.ExceptionAsync(() => supplying);

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Contains("did not become ready", error?.Message ?? coordinator.Status, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_ALateExitFromAStoppedRun_LeavesTheRoutedTunnelRunning()
    {
        // Arrange
        var host = new WireProxyHost(_program.Path, workRoot: _root);
        using var tunnel = new OnAnUnansweredPort(host);
        using var coordinator = Coordinator(tunnel, new VpnClientTransport());
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await supplying;
        using var stopped = new Process();

        // Act
        host.OnProcessExited(stopped);
        await Task.Delay(500);

        // Assert
        Assert.True(coordinator.Enabled);
        Assert.NotEqual(0, tunnel.HttpPort);
    }

    private VpnCoordinator Coordinator(IVpnTunnelProgram tunnel, VpnClientTransport transport)
    {
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        _fixture.GetMock<IHttpClientFactory>()
            .Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient());
        return new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
    }

    /// <summary>Starts with a listener that is the program's socket; returns the request it was sent.</summary>
    private async Task<string> StartAsProgramAsync(WireProxyHost sut)
    {
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await starting;
        return program.Requests[0];
    }

    private string Profile()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat(_fixture.Create<byte>(), 32).ToArray());
        return $"[Interface]\nPrivateKey = {key}\nAddress = 192.0.2.2/32\n\n"
               + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.1:51820\n";
    }
}
