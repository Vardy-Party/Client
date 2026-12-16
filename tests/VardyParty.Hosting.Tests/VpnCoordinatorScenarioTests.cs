using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// End-to-end walks of the real <see cref="VpnCoordinator"/> with its real collaborators
/// (<see cref="VpnStatusPublisher"/>, <see cref="VpnProfileSupply"/>, <see cref="VpnCarrierLifecycle"/>).
/// Fakes sit only at the edges: a stateful LocalService directory, the exit host, the carrier, the
/// WireGuard program and the clock. All hosts are documentation-range addresses.
/// </summary>
public sealed class VpnCoordinatorScenarioTests
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string BaseUrl = "http://192.0.2.10:8756";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static string Conf()
    {
        var privateKey = Convert.ToBase64String(new byte[32]);
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        return $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
    }

    private static VpnSnapshot Blank() => new(false, false, false, null, null, null, null, null);

    private static VpnSnapshot WithProfile() =>
        new(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);

    private static VpnSnapshot OtherDeviceExit(string token = "their-token") =>
        new(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, token, ExitCertSha256: Pin);

    /// <summary>A LocalService whose state survives between calls, like the real one.</summary>
    private sealed class FakeLocalService : IVpnDirectory
    {
        public VpnSnapshot? Current { get; set; } = Blank();

        public bool Down { get; set; }

        public Exception? EnableFailure { get; set; }

        /// <summary>Runs inside EnableAsync before it fails or succeeds (another device acting at that moment).</summary>
        public Action? OnEnable { get; set; }

        public Exception? DisableFailure { get; set; }

        public Exception? GetFailure { get; set; }

        /// <summary>Directory reads after this many succeed no more (a hiccup after the first probe).</summary>
        public int? FailGetsAfter { get; set; }

        public bool TokenlessEnable { get; set; }

        public string? AccessToken { get; set; } = "access-token";

        public string? ServedProfile { get; set; }

        public int Stores { get; private set; }

        public int Enables { get; private set; }

        public int TakeoverEnables { get; private set; }

        public int Disables { get; private set; }

        public int Gets { get; private set; }

        public string ConnectionId => "client-1";

        public string? ServiceBaseUrl => BaseUrl;

        public Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken)
        {
            Gets++;
            if (Down)
            {
                throw new InvalidOperationException("local-service was not found.");
            }

            if (GetFailure is { } getFailure)
            {
                throw getFailure;
            }

            if (FailGetsAfter is { } after && Gets > after)
            {
                throw new InvalidOperationException("local-service did not answer.");
            }

            return Task.FromResult(Current);
        }

        public Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken, bool takeover = false)
        {
            if (Down)
            {
                throw new InvalidOperationException("local-service was not found.");
            }

            Stores++;
            Current = (Current ?? Blank()) with { HasProfile = true, ExitDevice = "Blue Heron", ServerLabel = "192.0.2.10:51820" };
            return Task.FromResult(Current);
        }

        public Task<VpnSnapshot> EnableAsync(
            string listenHost,
            int listenPort,
            CancellationToken cancellationToken,
            bool takeover = false,
            bool ownerKeepsKey = false,
            string? exitCertSha256 = null)
        {
            if (Down)
            {
                throw new InvalidOperationException("local-service was not found.");
            }

            Enables++;
            if (takeover)
            {
                TakeoverEnables++;
            }

            OnEnable?.Invoke();
            if (EnableFailure is { } failure)
            {
                throw failure;
            }

            Current = new VpnSnapshot(
                true, true, false, "Blue Heron", "192.0.2.10:51820", listenHost, listenPort,
                TokenlessEnable ? null : "token-" + Enables, OwnerKeepsKey: ownerKeepsKey, ExitCertSha256: exitCertSha256);
            return Task.FromResult(Current);
        }

        public Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken)
        {
            if (Current is { } current)
            {
                Current = current with { ExitReady = ready };
            }

            return Task.FromResult(true);
        }

        public Task DisableAsync(CancellationToken cancellationToken, bool takeover = false)
        {
            Disables++;
            if (DisableFailure is { } disableFailure)
            {
                throw disableFailure;
            }

            Current = (Current ?? Blank()) with
            {
                Enabled = false,
                ExitReady = false,
                ListenHost = null,
                ListenPort = null,
                TunnelToken = null,
                ExitCertSha256 = null,
            };
            return Task.CompletedTask;
        }

        public Task<string?> FetchProfileAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ServedProfile);

        /// <summary>
        /// The self-test never answers and ignores its token. The coordinator starts one in the
        /// background after most scenario steps and writes <c>Status</c> when it ends; ending it
        /// (an answer, or a cancellation once these tests advance the fake clock past the 25 s
        /// budget) would race the scenario's own assertions. A run that never ends cannot write.
        /// Diagnostics wording is covered in <c>VpnCoordinatorTests</c>, not here.
        /// </summary>
        public Task<VpnSelfTestReport> RunSelfTestAsync(CancellationToken cancellationToken) =>
            new TaskCompletionSource<VpnSelfTestReport>(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        public Task<string?> AccessTokenAsync(CancellationToken cancellationToken) =>
            Task.FromResult(AccessToken);
    }

    private sealed class Rig : IDisposable
    {
        public Rig(IFixture fixture, bool canSupply = true, IVpnUsePreferencesStore? prefs = null, IVpnProfileStore? store = null, FakeTimeProvider? time = null, FakeLocalService? service = null)
        {
            Service = service ?? new FakeLocalService();
            Time = time ?? new FakeTimeProvider(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
            Prefs = prefs ?? new InMemoryVpnUsePreferencesStore();
            Store = store ?? new InMemoryVpnProfileStore();
            Exit = fixture.GetMock<IVpnExitHost>();
            Exit.Setup(e => e.SelectHost(BaseUrl)).Returns("192.0.2.20");
            Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), BaseUrl, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VpnExitBinding("192.0.2.20", 48732, Pin));
            Carrier = fixture.GetMock<IVpnCarrierHost>();
            Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Carrier.SetupGet(c => c.IsConnected).Returns(true);
            Tunnel = fixture.GetMock<IVpnTunnelProgram>();
            Tunnel.SetupGet(t => t.HttpPort).Returns(25345);
            Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((WireGuardTunnelStats?)null);
            Transport = new VpnClientTransport();
            Sut = new VpnCoordinator(
                Service,
                Exit.Object,
                Carrier.Object,
                Tunnel.Object,
                new FixedVpnSupplyGate(canSupply, canPromptForProfile: false),
                NullLogger<VpnCoordinator>.Instance,
                Transport,
                Store,
                usePreferences: Prefs,
                time: Time);
            Log = new StateLog(Sut);
        }

        public FakeLocalService Service { get; }

        public FakeTimeProvider Time { get; }

        public IVpnUsePreferencesStore Prefs { get; }

        public IVpnProfileStore Store { get; }

        public Mock<IVpnExitHost> Exit { get; }

        public Mock<IVpnCarrierHost> Carrier { get; }

        public Mock<IVpnTunnelProgram> Tunnel { get; }

        public VpnClientTransport Transport { get; }

        public VpnCoordinator Sut { get; }

        public StateLog Log { get; }

        public void Dispose() => Sut.Dispose();
    }

    private sealed class StateLog
    {
        private readonly object _gate = new();
        private readonly List<VpnConnectionState> _seen = [];

        public StateLog(IVpnCoordinator coordinator) =>
            coordinator.Changed += () =>
            {
                lock (_gate)
                {
                    _seen.Add(coordinator.ConnectionState);
                }
            };

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _seen.Count;
                }
            }
        }

        public IReadOnlyList<VpnConnectionState> Distinct()
        {
            lock (_gate)
            {
                var result = new List<VpnConnectionState>();
                foreach (var state in _seen)
                {
                    if (result.Count == 0 || result[^1] != state)
                    {
                        result.Add(state);
                    }
                }

                return result;
            }
        }
    }

    // ---- first run ----------------------------------------------------------------------

    [Fact]
    public async Task FirstRun_WithAProfile_StoresEnablesAndIsConnectedOnceTrafficIsProven()
    {
        // Arrange
        using var rig = new Rig(_fixture);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var beforeProof = rig.Sut.ConnectionState;
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Stores);
        Assert.Equal(1, rig.Service.Enables);
        Assert.Equal(0, rig.Service.TakeoverEnables);
        Assert.Equal(VpnConnectionState.Reconnecting, beforeProof);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        rig.Tunnel.Verify(t => t.StartAsync(Conf(), 25345, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FirstRun_OnAnIdleDevice_IsConnectedOnceTheInstalledRouteCarriesTheProbe_WithoutAnyAppConnection()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new System.IO.MemoryStream());
        rig.Sut.OwnRouteDialerFactory = _ => dialer.Object;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (rig.Sut.ConnectionState != VpnConnectionState.Connected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        // Assert
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(VpnPhase.Connected, rig.Sut.PhaseStatus.Phase);
        Assert.Same(dialer.Object, rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task FirstRun_WhenTheInstalledRouteCannotCarryTheProbe_StaysOnVerifyingTraffic()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        var dialer = _fixture.GetMock<IVpnDialer>();
        dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.IO.IOException("no route"));
        rig.Sut.OwnRouteDialerFactory = _ => dialer.Object;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await Task.Delay(200);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.NotEqual(VpnPhase.Connected, rig.Sut.PhaseStatus.Phase);
        dialer.Verify(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task FirstRun_WithAProfile_SavesTheProfileOnTheDeviceForNextTime()
    {
        // Arrange
        using var rig = new Rig(_fixture);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var saved = await rig.Store.LoadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(Conf(), saved);
    }

    [Fact]
    public async Task FirstRun_WithNoLocalService_RunsStandaloneAndStaysOn()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Down = true;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(0, rig.Service.Enables);
        Assert.Equal("VPN is on (this device).", rig.Sut.Status);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task FirstRun_WhenTheTunnelProgramFails_StaysOffAndNothingIsLeftClaimed()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("wireproxy would not start."));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("wireproxy would not start.", rig.Sut.Status);
        Assert.Equal(0, rig.Service.Enables);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    // ---- toggling -----------------------------------------------------------------------

    [Fact]
    public async Task Toggle_OffThenOn_ReleasesTheExitThenReclaimsItFromTheStoredProfile()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();

        // Act
        await rig.Sut.SetEnabledAsync(false);
        var offState = rig.Sut.ConnectionState;
        var offEnabled = rig.Sut.Enabled;
        await rig.Sut.SetEnabledAsync(true);
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.False(offEnabled);
        Assert.Equal(VpnConnectionState.Off, offState);
        Assert.Equal(1, rig.Service.Disables);
        Assert.Equal(2, rig.Service.Enables);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.NotNull(rig.Prefs.LoadUseVpn());
    }

    [Fact]
    public async Task Toggle_Off_PersistsTheChoiceAndOnClearsIt()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());

        // Act
        await rig.Sut.SetEnabledAsync(false);
        var afterOff = rig.Prefs.LoadUseVpn();
        await rig.Sut.SetEnabledAsync(true);
        var afterOn = rig.Prefs.LoadUseVpn();

        // Assert
        Assert.Equal(false, afterOff);
        Assert.Equal(true, afterOn);
    }

    [Fact]
    public async Task Toggle_Off_ThenAPollWhileTheExitIsStillUp_DoesNotReadopt()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await rig.Sut.SetEnabledAsync(false);

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task OptOut_Persisted_SurvivesARestartOfTheClient()
    {
        // Arrange
        var prefs = new InMemoryVpnUsePreferencesStore();
        var store = new InMemoryVpnProfileStore();
        using (var first = new Rig(_fixture, prefs: prefs, store: store))
        {
            await first.Sut.SupplyProfileAsync(Conf());
            await first.Sut.SetEnabledAsync(false);
        }

        var service = new FakeLocalService { Current = OtherDeviceExit() };

        // Act
        using var second = new Rig(AutoMoqFixture.Create(), prefs: prefs, store: store, service: service);
        await second.Sut.RefreshAsync();

        // Assert
        Assert.False(second.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, second.Sut.ConnectionState);
        Assert.Equal(0, service.Enables);
    }

    [Fact]
    public async Task AutoDefault_WithAReadyExitAndNoSavedChoice_TurnsOnWithoutSavingAChoice()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Null(rig.Prefs.LoadUseVpn());
        Assert.IsType<RemoteExitProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AutoDefault_WithNoProfileAtAll_StaysOffAndSavesNothing()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Null(rig.Prefs.LoadUseVpn());
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    // ---- local-service restarts, exits lost and recovered ----------------------------------

    [Fact]
    public async Task LocalServiceRestart_WhileTheOwnerIsOn_KeepsTheTunnelThenReattachesWhenItIsBack()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();
        var enablesBefore = rig.Service.Enables;
        rig.Tunnel.Invocations.Clear();

        // Act — LocalService goes away, a poll sees nothing, then it returns with no memory of the claim.
        rig.Service.Down = true;
        await rig.Sut.RefreshAsync();
        var whileDownEnabled = rig.Sut.Enabled;
        var whileDownDialer = rig.Transport.CurrentDialer;
        rig.Service.Down = false;
        rig.Service.Current = WithProfile();
        for (var poll = 0; poll < 2; poll++)
        {
            rig.Time.Advance(VpnCoordinator.DeferredAttachRetry + TimeSpan.FromSeconds(1));
            await rig.Sut.RefreshAsync();
        }

        // Assert — within two polls of it returning, the owner has re-claimed the exit on its own tunnel.
        Assert.True(whileDownEnabled);
        Assert.IsType<WireProxyDialer>(whileDownDialer);
        Assert.True(rig.Sut.Enabled);
        Assert.True(rig.Service.Enables > enablesBefore);
        Assert.Equal("VPN is on. Exit is Blue Heron.", rig.Sut.Status);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task Watcher_ExitOwnerBlipsThenRecovers_IsBlockedNeverDirectThenConnectedAgain()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        rig.Sut.MarkRouteVerified();
        var connected = rig.Sut.ConnectionState;

        // Act — the claim is still there but its token is gone: the owner is between sessions.
        rig.Service.Current = OtherDeviceExit() with { TunnelToken = null, ExitReady = false };
        await rig.Sut.RefreshAsync();
        var whileLost = rig.Sut.ConnectionState;
        var lostDialer = rig.Transport.CurrentDialer;
        rig.Service.Current = OtherDeviceExit("their-next-token");
        await rig.Sut.RefreshAsync();
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.Equal(VpnConnectionState.Connected, connected);
        Assert.Equal(VpnConnectionState.Reconnecting, whileLost);
        Assert.IsType<FailClosedDialer>(lostDialer);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.IsType<RemoteExitProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task Watcher_ExitReleasedByItsOwner_TurnsTheWatcherOffAndClearsTheRoute()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.RefreshAsync();
        rig.Sut.MarkRouteVerified();

        // Act
        rig.Service.Current = WithProfile();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        Assert.Null(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task Watcher_TheLocalServiceGoesAwayMidSession_NeverFallsBackToADirectRoute()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.RefreshAsync();
        rig.Sut.MarkRouteVerified();

        // Act
        rig.Service.Down = true;
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.NotNull(rig.Transport.CurrentDialer);
        Assert.NotNull(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task ProfileRemovedWhileOn_TheOwnerKeepsItsTunnelUntilTheUserTurnsOff()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();

        // Act — the service forgets the profile and the claim.
        rig.Service.Current = Blank();
        await rig.Sut.RefreshAsync();
        var stillOn = rig.Sut.Enabled;
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.True(stillOn);
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    // ---- failures during attach --------------------------------------------------------------

    [Fact]
    public async Task AttachFailure_TheOwnTunnelStaysOnAndTheAttachIsRetriedAfterTheBackoff()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new HttpRequestException("lan exit unreachable");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var enabledAfterFailure = rig.Sut.Enabled;
        var enablesAfterFailure = rig.Service.Enables;
        rig.Service.EnableFailure = null;
        await rig.Sut.RefreshAsync(); // inside the backoff: no retry yet
        var enablesInsideBackoff = rig.Service.Enables;
        rig.Time.Advance(VpnCoordinator.DeferredAttachRetry + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(enabledAfterFailure);
        Assert.Equal(1, enablesAfterFailure);
        Assert.Equal(enablesAfterFailure, enablesInsideBackoff);
        Assert.True(rig.Service.Enables > enablesInsideBackoff);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task AttachRace_AnotherDeviceClaimsTheExitFirst_ThisDeviceAdoptsItAndNeverDisablesIt()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act — by the time this device re-reads the directory the other device is live.
        var supply = rig.Sut.SupplyProfileAsync(Conf());
        await supply;
        rig.Service.EnableFailure = null;
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.RefreshAsync();
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.Equal(0, rig.Service.Disables);
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<RemoteExitProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    // ---- concurrency --------------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentRefreshesAndAToggle_NeitherDeadlockNorLeaveAHalfOnState()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();

        // Act
        var all = Task.WhenAll(
            rig.Sut.RefreshAsync(),
            rig.Sut.RefreshAsync(),
            rig.Sut.SetEnabledAsync(false),
            rig.Sut.RefreshAsync());
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)));

        // Assert
        Assert.Same(all, finished);
        await all;
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task ConcurrentSupplyAndDisable_AreSerialisedAndLeaveTheGateFree()
    {
        // Arrange
        using var rig = new Rig(_fixture);

        // Act
        var supply = rig.Sut.SupplyProfileAsync(Conf());
        var off = rig.Sut.SetEnabledAsync(false);
        var all = Task.WhenAll(supply, off);
        var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Same(all, finished);
        await all;
    }

    // ---- change notifications ---------------------------------------------------------------------

    [Fact]
    public async Task Changed_ForAFullLifecycle_AnnouncesEveryStateMoveInOrder()
    {
        // Arrange
        using var rig = new Rig(_fixture);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Equal(
            [VpnConnectionState.Reconnecting, VpnConnectionState.Connected, VpnConnectionState.Off],
            rig.Log.Distinct().SkipWhile(s => s == VpnConnectionState.Off).ToArray());
    }

    [Fact]
    public async Task Changed_AnIdenticalPollRaisesNoFurtherStateChange()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.RefreshAsync();
        rig.Sut.MarkRouteVerified();
        await rig.Sut.RefreshAsync();
        var statesBefore = rig.Log.Distinct().ToArray();

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(statesBefore, rig.Log.Distinct().ToArray());
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    // ---- profile supply branches -------------------------------------------------------------------

    [Fact]
    public async Task Supply_WhenTheDirectoryHiccupsAfterTheProbe_StillBecomesTheExit()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.FailGetsAfter = 1; // the probe answers, the next read fails

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Enables);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task Supply_WhenEnableLosesTheRaceToALiveExit_AdoptsItAndNeverDisablesIt()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.OnEnable = () => rig.Service.Current = OtherDeviceExit();
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(0, rig.Service.Disables);
        Assert.IsType<RemoteExitProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Supply_WhenEnableLosesTheRaceToAClaimThatIsNotReadyYet_WaitsBlockedAndStaysOn()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.OnEnable = () => rig.Service.Current = OtherDeviceExit() with { ExitReady = false };
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task Supply_WhenEnableIsRefusedAndNobodyHoldsTheExit_TurnsOffWithTheReason()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("VPN exit profile is in use by Red Kite.", rig.Sut.Status);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task Supply_WhenLocalServiceRefusesTheEnable_KeepsTheOwnTunnelOnAndRetriesLater()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new InvalidOperationException("local-service refused the exit.");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, but this device's own tunnel is up and routes its traffic.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
        Assert.Equal(1, rig.Service.Disables); // the half-made claim is released
    }

    [Fact]
    public async Task Supply_WhenLocalServiceGivesNoTunnelToken_KeepsTheOwnTunnelOnAndRetriesLater()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.TokenlessEnable = true;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, but this device's own tunnel is up and routes its traffic.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
        Assert.Equal(1, rig.Service.Disables); // the half-made claim is released
    }

    [Fact]
    public async Task Supply_WhenNotSignedInToLocalService_KeepsTheOwnTunnelOnAndRetriesLater()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.AccessToken = null;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, but this device's own tunnel is up and routes its traffic.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
        Assert.Equal(1, rig.Service.Disables); // the half-made claim is released
    }

    [Fact]
    public async Task SetEnabled_OnASupplierWithAStoredProfile_ReclaimsWithoutAsking()
    {
        // Arrange
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(Conf(), CancellationToken.None);
        using var rig = new Rig(_fixture, store: store);
        var asked = 0;
        rig.Sut.ProfileRequested += () => asked++;

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(0, asked);
        Assert.Equal(1, rig.Service.Enables);
    }

    [Fact]
    public async Task SetEnabled_OnASupplierWhoseProfileComesFromLocalService_FetchesStoresAndReclaims()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.ServedProfile = Conf();

        // Act
        await rig.Sut.SetEnabledAsync(true);
        var saved = await rig.Store.LoadAsync(CancellationToken.None);

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(Conf(), saved);
    }

    [Fact]
    public async Task SetEnabled_WhenThisDeviceCannotSupplyAndNoDeviceDoes_SaysSoAndStaysOff()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = WithProfile();

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("A profile is stored but no device is supplying the exit.", rig.Sut.Status);
    }

    [Fact]
    public async Task SetEnabled_WhenThePollThrowsSomethingUnexpected_ReportsNoExitInsteadOfFaulting()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.GetFailure = new TimeoutException("the directory timed out.");
        var changed = 0;
        rig.Sut.Changed += () => changed++;

        // Act
        await rig.Sut.SetEnabledAsync(true);

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("VPN exit is not available.", rig.Sut.Status);
        Assert.True(changed >= 1);
    }

    // ---- carrier lifecycle branches ------------------------------------------------------------------

    [Fact]
    public async Task Refresh_StandaloneOwnerWhoseDirectoryHiccupsAfterTheProbe_BacksOffInsteadOfAttaching()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Down = true;
        await rig.Sut.SupplyProfileAsync(Conf()); // standalone
        rig.Service.Down = false;
        rig.Service.GetFailure = null;
        rig.Service.FailGetsAfter = rig.Service.Gets + 1; // the probe read works, the snapshot read fails

        // Act
        await rig.Sut.RefreshAsync();
        rig.Service.FailGetsAfter = null;
        await rig.Sut.RefreshAsync(); // still inside the backoff

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(0, rig.Service.Enables);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
    }

    [Fact]
    public async Task Refresh_StandaloneOwnerWithLocalServiceBackAndFree_AttachesAfterTheBackoff()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Down = true;
        await rig.Sut.SupplyProfileAsync(Conf()); // standalone
        rig.Service.Down = false;
        rig.Service.Current = WithProfile();

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Enables);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Refresh_WhenTheOwnersClaimIsReleasedAndReclaimingIsRefused_KeepsTheOwnTunnelOn()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Service.Current = WithProfile();
        rig.Service.EnableFailure = new VpnExitInUseException("Red Kite");

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task Refresh_WhenTheOwnersClaimIsReleasedAndReclaimingFails_KeepsTheOwnTunnelOnAndRetries()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Service.Current = WithProfile();
        rig.Service.EnableFailure = new InvalidOperationException("local-service refused the exit.");

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
    }

    [Fact]
    public async Task Refresh_WhenTheSignInIsRefusedWhileOn_KeepsTheRouteAndSaysItIsRetrying()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        var dialer = rig.Transport.CurrentDialer;
        rig.Service.GetFailure = new VpnAuthException("local-service rejected the sign-in.");

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Same(dialer, rig.Transport.CurrentDialer);
        Assert.Equal("VPN is on. Refreshing sign-in with local-service (retrying).", rig.Sut.Status);
    }

    [Fact]
    public async Task Refresh_WhenTheSignInIsRefusedWhileOff_JustSaysOff()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        await rig.Sut.SetEnabledAsync(false);
        rig.Service.GetFailure = new VpnAuthException("local-service rejected the sign-in.");

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal("VPN is off.", rig.Sut.Status);
    }

    [Fact]
    public async Task Refresh_InTheBackground_NeverStartsATunnelAndResumingBringsTheOwnerBack()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.Sut.SetForegroundAsync(false);
        rig.Tunnel.Invocations.Clear();

        // Act
        await rig.Sut.RefreshAsync();
        var startedInBackground = rig.Tunnel.Invocations.Any(i => i.Method.Name == nameof(IVpnTunnelProgram.StartAsync));
        await rig.Sut.SetForegroundAsync(true);

        // Assert
        Assert.False(startedInBackground);
        Assert.True(rig.Sut.Enabled);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Dispose_AfterAFullLifecycle_StopsTheTunnelTheExitAndTheCarrier()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());

        // Act
        rig.Dispose();

        // Assert
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        rig.Exit.Verify(e => e.StopAsync(), Times.AtLeastOnce);
    }
}
