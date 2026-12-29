using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Client#454: the local-service check on start and on return to the app, while the VPN comes up.</summary>
public sealed class LocalServiceCheckOnReturnTests
{
    private const string Unavailable = "Local service unavailable. Ensure VardyParty Local Service is running on your LAN.";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly FakeTimeProvider _time = new();
    private readonly ConcurrentQueue<string?> _warnings = new();
    private int _checks;
    private volatile bool _available;
    private Func<Task<bool>>? _check;
    private Mock<IVpnCoordinator> _vpn = null!;

    [Fact]
    public async Task ReturningToTheApp_ClearsTheWarningFromBefore_AndChecksAtOnce()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: false, VpnConnectionState.Off);
        sut.Start();
        await Until(() => _warnings.LastOrDefault() == Unavailable);
        sut.SetForeground(false);
        _available = true;
        var before = Volatile.Read(ref _checks);

        // Act
        sut.SetForeground(true);

        // Assert (no time passes: the next check does not wait for its timer)
        await Until(() => Volatile.Read(ref _checks) > before);
        await Until(() => _warnings.LastOrDefault() is null);
    }

    [Fact]
    public async Task InTheBackground_NothingIsChecked()
    {
        // Arrange
        _available = true;
        using var sut = Monitor(vpnWanted: false, VpnConnectionState.Off);
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) == 1);
        sut.SetForeground(false);
        await Task.Delay(100);
        var before = Volatile.Read(ref _checks);

        // Act
        _time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100);

        // Assert
        Assert.Equal(before, Volatile.Read(ref _checks));
    }

    [Fact]
    public async Task WhileTheVpnIsStillComingUp_TheCheckRuns_AndAFailureIsNotReportedYet()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: true, VpnConnectionState.Reconnecting);

        // Act
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) >= 1);
        await Task.Delay(100);

        // Assert
        Assert.All(_warnings, Assert.Null);
    }

    [Theory]
    [InlineData(true, VpnConnectionState.Connected)]
    [InlineData(false, VpnConnectionState.Off)]
    public async Task WithTheVpnSettled_AFailedCheckIsReportedAtOnce(bool wanted, VpnConnectionState state)
    {
        // Arrange
        using var sut = Monitor(wanted, state);

        // Act
        sut.Start();

        // Assert
        await Until(() => _warnings.LastOrDefault() == Unavailable);
    }

    [Fact]
    public async Task AVpnThatNeverConnects_DoesNotHideAMissingServiceForEver()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: true, VpnConnectionState.Reconnecting);
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) >= 1);

        // Act
        for (var step = 0; step < 100 && _warnings.LastOrDefault() is null; step++)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(20);
        }

        // Assert
        Assert.Equal(Unavailable, _warnings.LastOrDefault());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, "requires authentication")]
    [InlineData(HttpStatusCode.Forbidden, false, "access denied")]
    [InlineData(null, true, "Certificate refused")]
    public async Task ARefusalWhileTheVpnIsStillComingUp_IsReportedAtOnce(HttpStatusCode? status, bool refused, string said)
    {
        // Arrange
        var trust = _fixture.GetMock<ILocalServiceTrust>();
        trust.SetupGet(t => t.LastRefusal).Returns(refused ? "Certificate refused" : null);
        trust.SetupGet(t => t.IsPinned).Returns(false);
        using var sut = Monitor(vpnWanted: true, VpnConnectionState.Reconnecting, status, trust.Object);

        // Act
        sut.Start();

        // Assert (no time passes)
        await Until(() => _warnings.LastOrDefault()?.Contains(said, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task AFailedVpn_IsNotWaitedFor()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: true, VpnConnectionState.Reconnecting, phase: VpnPhase.Failed);

        // Act
        sut.Start();

        // Assert
        await Until(() => _warnings.LastOrDefault() == Unavailable);
    }

    [Fact]
    public async Task ACheckStillRunningWhenTheAppIsBackgrounded_PublishesNothing()
    {
        // Arrange
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sut = Monitor(vpnWanted: false, VpnConnectionState.Off);
        _check = () => answer.Task;
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) == 1);

        // Act
        sut.SetForeground(false);
        answer.SetResult(false);
        await Task.Delay(100);

        // Assert
        Assert.All(_warnings, Assert.Null);
    }

    [Fact]
    public async Task ACheckThatStartedBeforeTheVpnConnected_AndFailsAfter_IsNotReported()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: true, VpnConnectionState.Reconnecting);
        _check = () =>
        {
            _vpn.SetupGet(v => v.ConnectionState).Returns(VpnConnectionState.Connected);
            return Task.FromResult(false);
        };

        // Act
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) == 1);
        await Task.Delay(100);

        // Assert
        Assert.All(_warnings, Assert.Null);
    }

    [Fact]
    public async Task ACancelThatIsNotTheMonitorsOwn_IsAFailedCheckWithItsDelay()
    {
        // Arrange
        using var sut = Monitor(vpnWanted: false, VpnConnectionState.Off);
        _check = () => Task.FromException<bool>(new OperationCanceledException("another caller's cancel"));

        // Act
        sut.Start();
        await Until(() => Volatile.Read(ref _checks) >= 1);
        await Task.Delay(100);

        // Assert (no time passes, so there is no second check)
        Assert.Equal(1, Volatile.Read(ref _checks));
        Assert.Equal("Unable to verify local service availability right now.", _warnings.LastOrDefault());
    }

    private LocalLanServiceAvailabilityMonitor Monitor(
        bool vpnWanted,
        VpnConnectionState state,
        HttpStatusCode? status = null,
        ILocalServiceTrust? trust = null,
        VpnPhase phase = VpnPhase.VerifyingTraffic)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(s => s.IsAvailableAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref _checks);
                return _check?.Invoke() ?? Task.FromResult(_available);
            });
        lan.SetupGet(s => s.LastHealthStatus).Returns(status);
        lan.SetupGet(s => s.UsesRemoteCompute).Returns(false);
        var vpn = _vpn = _fixture.GetMock<IVpnCoordinator>();
        vpn.SetupGet(v => v.WantsVpn).Returns(vpnWanted);
        vpn.SetupGet(v => v.ConnectionState).Returns(state);
        vpn.SetupGet(v => v.PhaseStatus).Returns(new VpnPhaseStatus(phase));
        var monitor = new LocalLanServiceAvailabilityMonitor(
            lan.Object,
            NullLogger<LocalLanServiceAvailabilityMonitor>.Instance,
            trust,
            vpn.Object,
            _time);
        monitor.WarningStream.Subscribe(warning => _warnings.Enqueue(warning));
        return monitor;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var attempt = 0; attempt < 250 && !done(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(done());
    }
}
