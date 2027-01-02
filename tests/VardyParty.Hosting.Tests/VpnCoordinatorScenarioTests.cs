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
using Microsoft.Extensions.Logging;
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

    internal static string Conf()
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
    internal sealed class FakeLocalService : IVpnDirectory
    {
        public VpnSnapshot? Current { get; set; } = Blank();

        public bool Down { get; set; }

        public Exception? EnableFailure { get; set; }

        /// <summary>Runs inside EnableAsync before it fails or succeeds (another device acting at that moment).</summary>
        public Action? OnEnable { get; set; }

        /// <summary>The next enable applies, and then its answer is lost.</summary>
        public Exception? EnableAnswerLost { get; set; }

        public Exception? StoreFailure { get; set; }

        public Exception? DisableFailure { get; set; }

        /// <summary>Runs when a release arrives (another device acting at that moment).</summary>
        public Action? OnRelease { get; set; }

        /// <summary>A release that never answers (LocalService reachable but stuck); it ends only when cancelled.</summary>
        public bool DisableHangs { get; set; }

        /// <summary>While set, a directory read waits for it, then answers with the state at THAT moment (a poll in flight).</summary>
        public TaskCompletionSource? GetHold { get; set; }

        /// <summary>Set when a read reached the hold.</summary>
        public TaskCompletionSource GetHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? GetFailure { get; set; }

        /// <summary>Whether the address answers a request without a sign-in.</summary>
        public bool Answers { get; set; } = true;

        /// <summary>The ask without a sign-in takes this long on the given clock, unless cancelled.</summary>
        public (TimeSpan Time, TimeProvider Clock)? SlowAsk { get; set; }

        public Exception? AskFailure { get; set; }

        public int Asks { get; private set; }

        public async Task<bool> AnswersAsync(CancellationToken cancellationToken)
        {
            Asks++;
            if (AskFailure is not null)
                throw AskFailure;
            if (SlowAsk is { } slow)
                await Task.Delay(slow.Time, slow.Clock, cancellationToken);
            return Answers;
        }

        /// <summary>Reads take this long on the given clock, and end early only when cancelled.</summary>
        public (TimeSpan Time, TimeProvider Clock)? SlowGet { get; set; }

        /// <summary>Directory reads after this many succeed no more (a hiccup after the first probe).</summary>
        public int? FailGetsAfter { get; set; }

        /// <summary>What those reads throw instead of "nothing answered".</summary>
        public Exception? LaterGetFailure { get; set; }

        public bool TokenlessEnable { get; set; }

        public string? AccessToken { get; set; } = "access-token";

        public string? ServedProfile { get; set; }

        public int Stores { get; private set; }

        public int Enables { get; private set; }

        public int TakeoverEnables { get; private set; }

        public int Disables { get; private set; }

        /// <summary>The tunnel token of the last release that named one.</summary>
        public string? ReleasedToken { get; private set; }

        public Task DisableOwnClaimAsync(string tunnelToken, CancellationToken cancellationToken)
        {
            ReleasedToken = tunnelToken;
            return ReleaseAsync(tunnelToken, takeover: false, cancellationToken);
        }

        /// <summary>local-service's rule: while a focused key holder's exit is live, only its own token may act on it.</summary>
        private bool IsLiveKeyHolder(string? tunnelToken) =>
            Current is { Enabled: true, ExitReady: true, OwnerKeepsKey: true } claim && claim.TunnelToken != tunnelToken;

        /// <summary>Whether the last release was sent from a thread-pool thread.</summary>
        public bool? DisabledOnPoolThread { get; private set; }

        public int Gets { get; private set; }

        public string ConnectionId => "client-1";

        /// <summary>What the Client would tell LocalService on play calls: true until told otherwise, like the real connection.</summary>
        public bool WantsVpn { get; private set; } = true;

        public void SetUseVpn(bool enabled) => WantsVpn = enabled;

        public string? ServiceBaseUrl => BaseUrl;

        private TimeProvider? _releaseClock;
        private bool _ownerSeen;
        private DateTimeOffset? _ownerGoneSince;

        /// <summary>The LAN exit does not answer local-service's connection, so it is not marked ready.</summary>
        public bool ExitProxyUnreachable { get; set; }

        /// <summary>local-service's rule: a claim whose owner was seen ready and then lost is released 30 s later.</summary>
        public void ReleaseGoneOwnersBy(TimeProvider time) => _releaseClock = time;

        private void SweepGoneOwner()
        {
            if (_releaseClock is not { } clock || !_ownerSeen || Current is not { Enabled: true, ExitReady: false })
            {
                _ownerGoneSince = null;
                return;
            }

            _ownerGoneSince ??= clock.GetUtcNow();
            if (clock.GetUtcNow() - _ownerGoneSince >= TimeSpan.FromSeconds(30))
            {
                Current = Released(Current);
                NewClaim();
            }
        }

        private static VpnSnapshot Released(VpnSnapshot claim) => claim with
        {
            Enabled = false,
            ExitReady = false,
            ListenHost = null,
            ListenPort = null,
            TunnelToken = null,
            ExitCertSha256 = null,
        };

        /// <summary>A claim that begins or ends has had no owner seen; such a claim is never released by the clock.</summary>
        private void NewClaim()
        {
            _ownerSeen = false;
            _ownerGoneSince = null;
        }

        public async Task<VpnSnapshot?> GetAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SweepGoneOwner();
            Gets++;
            if (SlowGet is { } slow)
            {
                await Task.Delay(slow.Time, slow.Clock, cancellationToken).ConfigureAwait(false);
            }

            if (GetHold is { } hold)
            {
                GetHeld.TrySetResult();
                await hold.Task.ConfigureAwait(false);
            }

            if (Down)
            {
                throw VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found."));
            }

            if (GetFailure is { } getFailure)
            {
                throw getFailure;
            }

            if (FailGetsAfter is { } after && Gets > after)
            {
                throw LaterGetFailure ?? VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service did not answer."));
            }

            return Current;
        }

        public Task<VpnSnapshot> StoreAsync(string conf, CancellationToken cancellationToken, bool takeover = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Down)
            {
                throw VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found."));
            }

            if (StoreFailure is { } storeFailure)
            {
                throw storeFailure;
            }

            Stores++;
            NewClaim();
            Current = (Current is { } stored ? Released(stored) : Blank()) with { HasProfile = true, ExitDevice = "Blue Heron", ServerLabel = "192.0.2.10:51820" };
            return Task.FromResult(Current);
        }

        public Task<VpnSnapshot> EnableAsync(
            string listenHost,
            int listenPort,
            CancellationToken cancellationToken,
            bool takeover = false,
            bool ownerKeepsKey = false,
            string? exitCertSha256 = null,
            string? tunnelToken = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Down)
            {
                throw VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found."));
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

            SweepGoneOwner();
            if (Current is not { HasProfile: true })
            {
                throw new InvalidOperationException("WireGuard profile is not stored");
            }

            // local-service: an enabled claim is rotated only for its own token (which it keeps); a takeover, or an
            // enable of a claim that is off, mints a new one. Either way the exit is not ready until marked.
            var rotate = Current is { Enabled: true } && !takeover;
            if (IsLiveKeyHolder(tunnelToken) || (rotate && Current!.TunnelToken != tunnelToken))
            {
                throw new VpnExitInUseException(Current!.ExitDevice);
            }

            var token = rotate ? Current!.TunnelToken : TokenlessEnable ? null : "token-" + Enables;
            NewClaim();
            Current = new VpnSnapshot(
                true, true, false, "Blue Heron", "192.0.2.10:51820", listenHost, listenPort,
                token, OwnerKeepsKey: ownerKeepsKey, ExitCertSha256: exitCertSha256);
            if (EnableAnswerLost is { } lost)
            {
                EnableAnswerLost = null;
                throw lost;
            }

            return Task.FromResult(Current);
        }

        public Task<bool> MarkReadyAsync(bool ready, string tunnelToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // local-service: only an enabled claim, and only for its own token.
            if (Current is not { Enabled: true } current || current.TunnelToken != tunnelToken)
            {
                throw new InvalidOperationException("local-service refused the ready mark.");
            }

            if (ready && ExitProxyUnreachable)
            {
                Current = current with { ExitReady = false };
                NewClaim();
                throw new InvalidOperationException("local-service could not reach the exit.");
            }

            _ownerSeen |= ready;

            Current = current with { ExitReady = ready };
            return Task.FromResult(true);
        }

        public Task DisableAsync(CancellationToken cancellationToken, bool takeover = false) =>
            ReleaseAsync(null, takeover, cancellationToken);

        private Task ReleaseAsync(string? tunnelToken, bool takeover, CancellationToken cancellationToken)
        {
            OnRelease?.Invoke();
            Disables++;
            DisabledOnPoolThread = Thread.CurrentThread.IsThreadPoolThread;
            if (DisableHangs)
            {
                return Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (DisableFailure is { } disableFailure)
            {
                throw disableFailure;
            }

            // local-service: an enabled claim ends only for its own token, or a takeover of one that is not a live key holder.
            if (Current is { Enabled: true } claim && claim.TunnelToken != tunnelToken && (!takeover || IsLiveKeyHolder(tunnelToken)))
            {
                throw new VpnExitInUseException(claim.ExitDevice);
            }

            NewClaim();
            Current = Released(Current ?? Blank());
            return Task.CompletedTask;
        }

        public int ProfileReads { get; private set; }

        public Task<string?> FetchProfileAsync(CancellationToken cancellationToken)
        {
            ProfileReads++;
            return Task.FromResult(ServedProfile);
        }

        /// <summary>Set for a test that reads the diagnostics line; otherwise the self-test never answers.</summary>
        public VpnSelfTestReport? SelfTestAnswer { get; set; }

        /// <summary>
        /// The self-test never answers and ignores its token. The coordinator starts one in the
        /// background after most scenario steps and writes <c>Status</c> when it ends; ending it
        /// (an answer, or a cancellation once these tests advance the fake clock past the 25 s
        /// budget) would race the scenario's own assertions. A run that never ends cannot write.
        /// Diagnostics wording is covered in <c>VpnCoordinatorTests</c>, not here.
        /// </summary>
        public Task<VpnSelfTestReport> RunSelfTestAsync(CancellationToken cancellationToken) =>
            SelfTestAnswer is { } answer
                ? Task.FromResult(answer)
                : new TaskCompletionSource<VpnSelfTestReport>(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        public Task<string?> AccessTokenAsync(CancellationToken cancellationToken) =>
            Task.FromResult(AccessToken);
    }

    internal sealed class LogCapture : ILogger<VpnCoordinator>
    {
        public List<string> Informations { get; } = [];

        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            var target = logLevel == LogLevel.Information ? Informations : logLevel == LogLevel.Warning ? Warnings : null;
            if (target is null)
                return;
            lock (target)
                target.Add(text);
        }
    }

    internal sealed class Rig : IDisposable
    {
        public Rig(IFixture fixture, bool canSupply = true, IVpnUsePreferencesStore? prefs = null, IVpnProfileStore? store = null, FakeTimeProvider? time = null, FakeLocalService? service = null, Func<int, IVpnDialer>? ownRoute = null, ILogger<VpnCoordinator>? logger = null, TimeSpan? closeBudget = null, bool keepsKey = false)
        {
            Service = service ?? new FakeLocalService();
            Time = time ?? new FakeTimeProvider(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
            Prefs = prefs ?? new InMemoryVpnUsePreferencesStore();
            Store = store ?? new InMemoryVpnProfileStore();
            Exit = fixture.GetMock<IVpnExitHost>();
            Exit.Setup(e => e.SelectHost(BaseUrl)).Returns("192.0.2.20");
            Exit.Setup(e => e.StartAsync(It.IsAny<IVpnDialer>(), BaseUrl, It.IsAny<CancellationToken>()))
                .Returns((IVpnDialer _, string _, CancellationToken cancellationToken) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(new VpnExitBinding("192.0.2.20", 48732, Pin));
                });
            Carrier = fixture.GetMock<IVpnCarrierHost>();
            Carrier.Setup(c => c.StartAsync(It.IsAny<VpnCarrierRequest>(), It.IsAny<CancellationToken>()))
                .Returns((VpnCarrierRequest _, CancellationToken cancellationToken) => Unless(cancellationToken));
            Carrier.SetupGet(c => c.IsConnected).Returns(true);
            Tunnel = fixture.GetMock<IVpnTunnelProgram>();
            Tunnel.SetupGet(t => t.HttpPort).Returns(25345);
            Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string _, int _, CancellationToken cancellationToken) => Unless(cancellationToken));
            Tunnel.Setup(t => t.ReadStatsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((WireGuardTunnelStats?)null);
            Transport = new VpnClientTransport();
            Sut = new VpnCoordinator(
                Service,
                Exit.Object,
                Carrier.Object,
                Tunnel.Object,
                Transport,
                new FixedVpnSupplyGate(canSupply, canPromptForProfile: false, keepsKey),
                logger ?? NullLogger<VpnCoordinator>.Instance,
                Store,
                usePreferences: Prefs,
                time: Time,
                ownRouteDialerFactory: ownRoute ?? TestOwnRoute.Refusing)
            {
                RouteProbeBackoff = TimeSpan.Zero,
                CloseReleaseBudget = closeBudget ?? TimeSpan.FromSeconds(2),
            };
            Log = new StateLog(Sut);
        }

        /// <summary>A collaborator that honours its token, as the real ones do: cancelled means it did nothing.</summary>
        public static Task Unless(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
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

        /// <summary>
        /// Completes when the chip reaches <paramref name="wanted"/>: a signal from the coordinator's own
        /// <c>Changed</c> event, not a poll. The 30 s ceiling only turns a hang into a failure.
        /// </summary>
        public async Task WaitForConnectionStateAsync(VpnConnectionState wanted)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged()
            {
                if (Sut.ConnectionState == wanted)
                {
                    reached.TrySetResult();
                }
            }

            Sut.Changed += OnChanged;
            try
            {
                OnChanged();
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Sut.Changed -= OnChanged;
            }
        }
    }

    /// <summary>An own-tunnel dialer factory whose dialers connect (or all fail with <c>failure</c>) and count every dial: one dial is one route probe.</summary>
    internal sealed class OwnRoute
    {
        private int _dials;
        private readonly TaskCompletionSource _attemptsMade = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OwnRoute(IFixture fixture, Exception? failure = null, int failFirst = 0)
        {
            Fixture = fixture;
            Failure = failure;
            FailFirst = failFirst;
        }

        /// <summary>With a failure set: only the first this-many dials fail, later ones connect (0 = every dial fails).</summary>
        private int FailFirst { get; }

        /// <summary>While set, a dial waits for it before connecting (a proof held open).</summary>
        public TaskCompletionSource? Hold { get; set; }

        /// <summary>Completes when the first dial starts.</summary>
        public TaskCompletionSource DialStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private IFixture Fixture { get; }

        private Exception? Failure { get; }

        public int Dials => Volatile.Read(ref _dials);

        /// <summary>Completes once the probe has made all of its attempts (nothing it does after that can change the state).</summary>
        public Task AttemptsMade => _attemptsMade.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public Func<int, IVpnDialer> Factory => _ =>
        {
            // One fixture freezes one mock per type, so every installed dialer gets a fixture of its own.
            var dialer = AutoMoqFixture.Create().GetMock<IVpnDialer>();
            dialer.Setup(d => d.DialAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    var n = Interlocked.Increment(ref _dials);
                    DialStarted.TrySetResult();
                    if (n >= VpnCoordinator.RouteProbeAttempts && Failure is not null)
                    {
                        _attemptsMade.TrySetResult();
                    }

                    if (Hold is { } hold)
                    {
                        return hold.Task.ContinueWith<Stream>(_ => new MemoryStream(), TaskScheduler.Default);
                    }

                    return Failure is not null && (FailFirst == 0 || n <= FailFirst)
                        ? Task.FromException<Stream>(Failure)
                        : Task.FromResult<Stream>(new MemoryStream());
                });
            return dialer.Object;
        };
    }

    internal sealed class StateLog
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
        Assert.IsType<TestOwnRoute.RefusingDialer>(rig.Transport.CurrentDialer);
        rig.Tunnel.Verify(t => t.StartAsync(Conf(), 25345, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FirstRun_OnAnIdleDevice_IsConnectedOnceTheInstalledRouteCarriesTheProbe_WithoutAnyAppConnection()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(VpnPhase.Connected, rig.Sut.PhaseStatus.Phase);
        Assert.Equal(0, appConnections);
        Assert.Equal(1, route.Dials);
    }

    [Fact]
    public async Task FirstRun_WhenTheInstalledRouteCannotCarryTheProbe_StaysOnVerifyingTrafficUntilAnAppConnectionGetsThrough()
    {
        // Arrange
        var route = new OwnRoute(_fixture, new System.IO.IOException("no route"));
        using var rig = new Rig(_fixture, ownRoute: route.Factory);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await route.AttemptsMade;
        var afterTheProbe = rig.Sut.ConnectionState;
        var phaseAfterTheProbe = rig.Sut.PhaseStatus.Phase;
        rig.Transport.NotifyConnectSucceeded();

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, afterTheProbe);
        Assert.NotEqual(VpnPhase.Connected, phaseAfterTheProbe);
        Assert.Equal(VpnCoordinator.RouteProbeAttempts, route.Dials);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task ExitStartUp_FromAStoredProfile_IsConnectedOnceTheInstalledRouteCarriesTheProbe_WithoutAnyAppConnection()
    {
        // Arrange
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(Conf(), CancellationToken.None);
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, store: store, ownRoute: route.Factory);
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        await rig.Sut.SetEnabledAsync(true);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(0, appConnections);
        Assert.Equal(1, route.Dials);
    }

    [Fact]
    public async Task ExitStartUp_WhenTheOtherDevicesExitIsReleased_ThisDeviceBecomesTheExitAndIsConnectedWithoutAnyAppConnection()
    {
        // Arrange
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(Conf(), CancellationToken.None);
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, store: store, ownRoute: route.Factory);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        var watching = rig.Sut.Enabled;
        var dialsWhileWatching = route.Dials;
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        rig.Service.Current = WithProfile();
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.True(watching);
        Assert.Equal(0, dialsWhileWatching);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(0, appConnections);
        Assert.Equal(1, route.Dials);
    }
    [Fact]
    public async Task SelfHeal_AfterAFailClosedInstall_IsConnectedAgainWithoutAnyAppConnection()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        rig.Sut.UseRoute(FailClosedDialer.Instance);
        var blocked = rig.Sut.ConnectionState;
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        rig.Sut.RestoreOwnerRouteIfBlocked();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, blocked);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(0, appConnections);
        Assert.Equal(2, route.Dials);
    }

    [Fact]
    public async Task CrashRestart_AfterTheTunnelProgramDiesAndComesBack_IsConnectedAgainWithoutAnyAppConnection()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: route.Factory);
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        rig.Tunnel.Raise(t => t.ExitedUnexpectedly += null);
        var whileRestarting = rig.Sut.ConnectionState;
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, whileRestarting);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(0, appConnections);
        Assert.Equal(2, route.Dials);
    }

    // ---- end to end: the real WireProxyDialer over a loopback HTTP CONNECT proxy ----------

    [Fact]
    public async Task EndToEnd_TheRealWireProxyDialerCarriesTheProbe_SoConnectedArrivesRightAfterTheRouteIsInstalled()
    {
        // Arrange
        using var proxy = new FakeConnectProxy("HTTP/1.1 200 Connection established");
        using var rig = new Rig(_fixture, ownRoute: _ => new WireProxyDialer(proxy.Port));
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        var request = Assert.Single(proxy.Requests);
        Assert.Equal($"CONNECT {VpnCoordinator.TrafficCheckHost}:{VpnCoordinator.TrafficCheckPort} HTTP/1.1", request);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.Equal(0, appConnections);
        var installed = Assert.IsType<WireProxyDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(proxy.Port, installed.HttpPort);
        Assert.NotEqual(VpnCoordinator.WireProxyHttpPort, installed.HttpPort);
    }

    [Fact]
    public async Task EndToEnd_WhenTheProxyRefusesTheConnect_TheRealDialerLeavesTheRouteUnverified()
    {
        // Arrange
        using var proxy = new FakeConnectProxy("HTTP/1.1 502 Bad Gateway");
        using var rig = new Rig(_fixture, ownRoute: _ => new WireProxyDialer(proxy.Port));

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await proxy.WaitForRequestsAsync(VpnCoordinator.RouteProbeAttempts);

        // Assert
        Assert.Equal(VpnCoordinator.RouteProbeAttempts, proxy.Requests.Count);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.False(rig.Sut.IsRouteVerified);
    }

    /// <summary>
    /// A stand-in for wireproxy's HTTP listener on a random loopback port: it records each CONNECT request
    /// line and answers with the given status line. No packet leaves the machine.
    /// </summary>
    private sealed class FakeConnectProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _statusLine;
        private readonly object _gate = new();
        private readonly List<string> _requests = [];
        private TaskCompletionSource? _waiting;
        private int _waitingFor;

        public FakeConnectProxy(string statusLine)
        {
            _statusLine = statusLine;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToList();
                }
            }
        }

        public Task WaitForRequestsAsync(int count)
        {
            lock (_gate)
            {
                if (_requests.Count >= count)
                {
                    return Task.CompletedTask;
                }

                _waitingFor = count;
                _waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var received = new StringBuilder();
                    var buffer = new byte[512];
                    while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    lock (_gate)
                    {
                        _requests.Add(received.ToString().Split("\r\n")[0]);
                        if (_waiting is not null && _requests.Count >= _waitingFor)
                        {
                            _waiting.TrySetResult();
                        }
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(_statusLine + "\r\n\r\n"), _stop.Token);
                    while (await stream.ReadAsync(buffer, _stop.Token) > 0)
                    {
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
                {
                }
            }
        }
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
        // The viewer asked for VPN and it did not start: not Off (blocked, and it says so).
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
    }

    // ---- a saved On found again after a restart -------------------------------------------

    private static IVpnUsePreferencesStore SavedChoice(bool on)
    {
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(on);
        return prefs;
    }

    private static FakeLocalService ServiceWithAStoredProfile() =>
        new() { Current = WithProfile(), ServedProfile = Conf() };

    [Fact]
    public async Task Restart_WithASavedOnAndNoExitAnywhere_StartsThisDevicesExitAndIsConnectedWithoutAnyAppConnection()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), ownRoute: route.Factory);
        var appConnections = 0;
        rig.Transport.ConnectSucceeded += () => appConnections++;
        var beforeThePoll = rig.Sut.ConnectionState;

        // Act
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, beforeThePoll);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Enables);
        Assert.Equal(0, appConnections);
        Assert.True(rig.Service.WantsVpn);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Restart_WithASavedOnAndAnotherDevicesLiveExit_AdoptsItAndNeverStartsItsOwn()
    {
        // Arrange
        var service = ServiceWithAStoredProfile();
        service.Current = OtherDeviceExit();
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: service);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(0, rig.Service.Enables);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Restart_WithASavedOn_LogsOneStartupDecisionLineWithoutSecrets()
    {
        // Arrange
        var log = new LogCapture();
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), logger: log);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        var line = Assert.Single(log.Informations, l => l.StartsWith("VPN startup decision:", StringComparison.Ordinal));
        Assert.Contains("choice=on", line);
        Assert.Contains("canSupply=True", line);
        Assert.Contains("hasProfile=True", line);
        Assert.Contains("willStartExit=True", line);
    }

    [Fact]
    public async Task Restart_WithASavedOnAndNoExit_WarnsOnceTheWantedAndActualStatesHaveDifferedForTenSeconds()
    {
        // Arrange
        var log = new LogCapture();
        using var rig = new Rig(_fixture, canSupply: false, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), logger: log);
        await rig.Sut.RefreshAsync();
        var quiet = log.Warnings.Count(w => w.StartsWith("VPN wanted but no exit", StringComparison.Ordinal));

        // Act
        rig.Time.Advance(VpnCoordinator.WantedButNoExitLogAfter + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(0, quiet);
        Assert.Equal(1, log.Warnings.Count(w => w.StartsWith("VPN wanted but no exit", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Restart_WithASavedOnAndNoExit_PhaseIsOffWhileTheStateIsReconnecting()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false, prefs: SavedChoice(true), service: ServiceWithAStoredProfile());

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.Equal(VpnPhase.Off, rig.Sut.PhaseStatus.Phase);
        Assert.Contains("no device is supplying", rig.Sut.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Restart_WithASavedOff_NeverStartsAnExitAndSaysOff()
    {
        // Arrange
        using var rig = new Rig(_fixture, prefs: SavedChoice(false), service: ServiceWithAStoredProfile());

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        Assert.False(rig.Sut.WantsVpn);
        Assert.False(rig.Service.WantsVpn);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Restart_WithASavedOnInTheBackground_StartsNothingUntilTheAppResumes_ThenStartsItsOwnExit()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), ownRoute: route.Factory);
        await rig.Sut.SetForegroundAsync(false);

        // Act
        await rig.Sut.RefreshAsync();
        var startedInTheBackground = rig.Tunnel.Invocations.Count(i => i.Method.Name == nameof(IVpnTunnelProgram.StartAsync));
        await rig.Sut.SetForegroundAsync(true);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(0, startedInTheBackground);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Enables);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Restart_WithASavedOnWhenLocalServiceHoldsNoProfile_DoesNotStartAndKeepsSayingOnWithNoExit()
    {
        // Arrange
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: new FakeLocalService { Current = Blank() });

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.True(rig.Service.WantsVpn);
        rig.Tunnel.Verify(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Restart_WithASavedOnWhenTheStartFails_KeepsUseVpnOnSaysWhyAndBacksOffInsteadOfSpinning()
    {
        // Arrange
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile());
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("wireproxy would not start."));

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var startsInsideThePause = rig.Tunnel.Invocations.Count(i => i.Method.Name == nameof(IVpnTunnelProgram.StartAsync));
        rig.Time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        var startsAfterThePause = rig.Tunnel.Invocations.Count(i => i.Method.Name == nameof(IVpnTunnelProgram.StartAsync));

        // Assert
        Assert.Equal(1, startsInsideThePause);
        Assert.Equal(2, startsAfterThePause);
        Assert.False(rig.Sut.Enabled);
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
        Assert.True(rig.Sut.WantsVpn);
        Assert.True(rig.Service.WantsVpn);
        Assert.Equal(true, rig.Prefs.LoadUseVpn());
        Assert.Equal("wireproxy would not start.", rig.Sut.Status);
    }

    [Fact]
    public async Task Restart_WithASavedOnWhenAnotherDeviceClaimsTheExitFirst_DoesNotPauseAndAdoptsItOnTheNextPoll()
    {
        // Arrange - Windows and a phone both saved On: this device loses the claim race
        var service = ServiceWithAStoredProfile();
        service.OnEnable = () => service.Current = OtherDeviceExit();
        service.EnableFailure = new VpnExitInUseException("Red Kite");
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: service);

        // Act
        await rig.Sut.RefreshAsync();
        var statusAfterTheRace = rig.Sut.Status;
        service.EnableFailure = null;
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Contains("in use on another device", statusAfterTheRace);
        Assert.True(rig.Sut.Enabled);
        Assert.Equal(1, rig.Service.Enables);
        Assert.Equal(true, rig.Prefs.LoadUseVpn());
    }

    [Fact]
    public async Task Restart_WithASavedOnWhenTheStartFails_NamesTheCauseInTheLogAndStaysBlocked()
    {
        // Arrange
        var log = new LogCapture();
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), logger: log);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("wireproxy would not start."));

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Contains(log.Warnings, w => w.Contains("wireproxy would not start.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_WithASavedOnAndAFailingStart_LogsTheStartupDecisionOnceNotOncePerRetry()
    {
        // Arrange
        var log = new LogCapture();
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: ServiceWithAStoredProfile(), logger: log);
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("wireproxy would not start."));

        // Act
        await rig.Sut.RefreshAsync();
        rig.Time.Advance(VpnCoordinator.AutoStartRetry + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(1, log.Informations.Count(l => l.StartsWith("VPN startup decision:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TurningOffAndOnAgain_StartsTheWantedButNoExitClockFromZero()
    {
        // Arrange
        var log = new LogCapture();
        var prefs = SavedChoice(true);
        using var rig = new Rig(_fixture, canSupply: false, prefs: prefs, service: ServiceWithAStoredProfile(), logger: log);
        await rig.Sut.RefreshAsync();
        rig.Time.Advance(TimeSpan.FromHours(10));
        await rig.Sut.SetEnabledAsync(false);
        await rig.Sut.RefreshAsync();
        rig.Time.Advance(TimeSpan.FromHours(10));

        // Act
        await rig.Sut.SetEnabledAsync(true);
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.DoesNotContain(log.Warnings, w => w.StartsWith("VPN wanted but no exit for", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheViewersOff_AfterASavedOnWithNoExit_SendsVpnOffAndShowsOff()
    {
        // Arrange
        using var rig = new Rig(_fixture, prefs: SavedChoice(true), service: new FakeLocalService { Current = Blank() });
        await rig.Sut.RefreshAsync();
        var whileWantedWithoutAnExit = rig.Sut.ConnectionState;

        // Act
        await rig.Sut.SetEnabledAsync(false);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, whileWantedWithoutAnExit);
        Assert.Equal(VpnConnectionState.Off, rig.Sut.ConnectionState);
        Assert.False(rig.Sut.WantsVpn);
        Assert.False(rig.Service.WantsVpn);
        Assert.Equal(false, rig.Prefs.LoadUseVpn());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeaderAndChipDeriveFromTheSameFact_WantsVpnIsExactlyWhenTheChipIsNotOff(bool savedOn)
    {
        // Arrange
        using var rig = new Rig(_fixture, prefs: SavedChoice(savedOn), service: new FakeLocalService { Current = Blank() });

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(savedOn, rig.Service.WantsVpn);
        Assert.Equal(rig.Service.WantsVpn, rig.Sut.WantsVpn);
        Assert.Equal(rig.Sut.WantsVpn, rig.Sut.ConnectionState != VpnConnectionState.Off);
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
    public async Task LocalServiceRestart_WhileTheOwnerIsOn_BlocksWhenItCannotHoldTheClaim_ThenJoinsAgain()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.MarkRouteVerified();
        var enablesBefore = rig.Service.Enables;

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

        // Assert — within two polls of it returning, the owner has re-claimed the exit.
        Assert.True(whileDownEnabled);
        Assert.IsType<TestOwnRoute.RefusingDialer>(whileDownDialer);
        Assert.True(rig.Sut.Enabled);
        Assert.True(rig.Service.Enables > enablesBefore);
        Assert.Equal("VPN is on. This device is the exit: Blue Heron.", rig.Sut.Status);
        Assert.IsType<TestOwnRoute.RefusingDialer>(rig.Transport.CurrentDialer);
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
    public async Task AttachFailure_TrafficIsBlockedAndTheAttachIsRetriedAtTheNextPoll()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new HttpRequestException("lan exit unreachable");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var enabledAfterFailure = rig.Sut.Enabled;
        var routeAfterFailure = rig.Transport.CurrentDialer;
        rig.Service.EnableFailure = null;
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.True(enabledAfterFailure);
        Assert.IsType<FailClosedDialer>(routeAfterFailure);
        Assert.Equal(2, rig.Service.Enables);
        Assert.IsType<TestOwnRoute.RefusingDialer>(rig.Transport.CurrentDialer);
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
        Assert.IsType<TestOwnRoute.RefusingDialer>(rig.Transport.CurrentDialer);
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
        // The viewer asked for VPN and got no exit: not Off (blocked, and it says so).
        Assert.Equal(VpnConnectionState.Reconnecting, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task Supply_WhenLocalServiceRefusesTheEnable_StopsTheTunnelAndRetries()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.EnableFailure = new InvalidOperationException("local-service refused the exit.");

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, so the tunnel is stopped and traffic is blocked.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
        Assert.Equal(1, rig.Service.Disables); // the half-made claim is released
    }

    [Fact]
    public async Task Supply_WhenLocalServiceGivesNoTunnelToken_StopsTheTunnelAndRetries()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.TokenlessEnable = true;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, so the tunnel is stopped and traffic is blocked.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.Contains("retrying", rig.Sut.Status);
        Assert.Equal(1, rig.Service.Disables); // the half-made claim is released
    }

    [Fact]
    public async Task Supply_WhenNotSignedInToLocalService_StopsTheTunnelAndRetries()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.AccessToken = null;

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());

        // Assert — the LAN exit attach failed, so the tunnel is stopped and traffic is blocked.
        Assert.True(rig.Sut.Enabled);
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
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
        Assert.IsType<TestOwnRoute.RefusingDialer>(rig.Transport.CurrentDialer);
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
    public async Task Refresh_WhenTheOwnersClaimIsReleasedAndReclaimingIsRefused_StopsTheTunnel()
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
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
        Assert.Equal(0, rig.Service.Disables);
    }

    [Fact]
    public async Task Refresh_WhenTheOwnersClaimIsReleasedAndReclaimingFails_StopsTheTunnelAndRetries()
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
        Assert.IsType<FailClosedDialer>(rig.Transport.CurrentDialer);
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

    [Fact]
    public async Task Adopter_WhenTheOwnersExitDropsAndReturns_ProvesTheNewRouteItselfAndIsConnectedWithoutAnyAppTrafficOrToggle()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => route.Factory(0);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var dialsAfterFirstAdopt = route.Dials;

        // Act — the owner's tunnel drops (claim kept, exit not ready), then it returns with a new session.
        rig.Service.Current = OtherDeviceExit() with { TunnelToken = null, ExitReady = false };
        await rig.Sut.RefreshAsync();
        var whileLost = rig.Sut.ConnectionState;
        var blockedWhileLost = rig.Transport.CurrentDialer is FailClosedDialer;
        rig.Service.Current = OtherDeviceExit("their-next-token");
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, whileLost);
        Assert.True(blockedWhileLost);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
        Assert.True(rig.Sut.IsRouteVerified);
        Assert.True(route.Dials > dialsAfterFirstAdopt);
    }

    [Fact]
    public async Task Adopter_WhenTheReturnedExitCannotBeReachedAtFirst_StaysBlockedNotConnected_ThenTheReinstalledRouteIsProved()
    {
        // Arrange — the first route probe has to fail all its attempts; a later poll tries again and succeeds.
        var failing = new OwnRoute(_fixture, new IOException("connection refused"));
        var working = new OwnRoute(_fixture);
        var dialers = new Queue<OwnRoute>([failing, working]);
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => (dialers.Count > 1 ? dialers.Dequeue() : dialers.Peek()).Factory(0);
        rig.Service.Current = OtherDeviceExit();

        // Act
        await rig.Sut.SetEnabledAsync(true);
        await failing.AttemptsMade;
        var afterFailedProof = rig.Sut.ConnectionState;
        var verifiedAfterFailure = rig.Sut.IsRouteVerified;
        rig.Service.Current = OtherDeviceExit() with { TunnelToken = null, ExitReady = false };
        await rig.Sut.RefreshAsync();
        rig.Service.Current = OtherDeviceExit("their-next-token");
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, afterFailedProof);
        Assert.False(verifiedAfterFailure);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task Adopter_WithAVerifiedRoute_DoesNotProveAgainAtEveryPoll()
    {
        // Arrange
        var route = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => route.Factory(0);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);
        var dials = route.Dials;

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(dials, route.Dials);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    [Fact]
    public async Task OwnerExit_IsStillProvedByItsOwnProbeAndNeverByTheAdopterProof()
    {
        // Arrange
        var own = new OwnRoute(_fixture);
        var remote = new OwnRoute(_fixture);
        using var rig = new Rig(_fixture, ownRoute: own.Factory);
        rig.Sut.RemoteDialerFactory = (_, _, _) => remote.Factory(0);

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.True(own.Dials >= 1);
        Assert.Equal(0, remote.Dials);
    }

    [Fact]
    public async Task Adopter_WhenTheFirstProofFailsOnAnUnchangedExit_APlainPollAfterTheCooldownProvesItWithoutAnyDropOrReinstall()
    {
        // Arrange — the exit never changes; the first proof fails all its attempts, later dials connect.
        var route = new OwnRoute(_fixture, new IOException("connection refused"), failFirst: VpnCoordinator.RouteProbeAttempts);
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => route.Factory(0);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await route.AttemptsMade;
        await WaitUntilAsync(() => !rig.Sut.IsRouteProbeRunning);
        var afterFailedProof = rig.Sut.ConnectionState;

        // Act
        rig.Time.Advance(VpnCoordinator.AdopterProofCooldown + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, afterFailedProof);
        Assert.True(rig.Sut.IsRouteVerified);
        Assert.Equal(VpnCoordinator.RouteProbeAttempts + 1, route.Dials);
    }

    [Fact]
    public async Task Adopter_AfterAFailedProof_PollsInsideTheCooldownDoNotDialAgain()
    {
        // Arrange
        var route = new OwnRoute(_fixture, new IOException("connection refused"));
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => route.Factory(0);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await route.AttemptsMade;
        await WaitUntilAsync(() => !rig.Sut.IsRouteProbeRunning);
        var dialsAfterFirstProof = route.Dials;

        // Act
        rig.Time.Advance(VpnCoordinator.AdopterProofCooldown - TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var dialsInsideTheCooldown = route.Dials;
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        await rig.Sut.RefreshAsync();
        await route.AttemptsMade;
        await WaitUntilAsync(() => route.Dials > dialsAfterFirstProof);

        // Assert
        Assert.Equal(dialsAfterFirstProof, dialsInsideTheCooldown);
        Assert.True(route.Dials > dialsAfterFirstProof);
    }

    [Fact]
    public async Task Adopter_WhileAProofIsStillRunning_PollsNeverStartAnotherOne()
    {
        // Arrange — the first proof's dial is held open.
        var route = new OwnRoute(_fixture) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Sut.RemoteDialerFactory = (_, _, _) => route.Factory(0);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);
        await route.DialStarted.Task;

        // Act
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        await rig.Sut.RefreshAsync();
        var dialsWhileHeld = route.Dials;
        route.Hold.SetResult();
        await rig.WaitForConnectionStateAsync(VpnConnectionState.Connected);

        // Assert
        Assert.Equal(1, dialsWhileHeld);
        Assert.Equal(1, route.Dials);
        Assert.True(rig.Sut.IsRouteVerified);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition was never reached.");
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Dispose_WhenThisDeviceIsTheAttachedExit_ReleasesTheClaimAtOnce()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        var claimedBefore = rig.Service.Current is { Enabled: true };

        // Act
        rig.Dispose();

        // Assert
        Assert.True(claimedBefore);
        Assert.Equal(1, rig.Service.Disables);
        Assert.False(rig.Service.Current!.Enabled);
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Dispose_WhenThisDeviceOnlyAdoptsAnotherDevicesExit_LeavesThatClaimAlone()
    {
        // Arrange
        var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);

        // Act
        rig.Dispose();

        // Assert
        Assert.Equal(0, rig.Service.Disables);
        Assert.True(rig.Service.Current!.Enabled);
    }

    [Fact]
    public async Task Dispose_WhenNoThreadCanBeStartedForTheRelease_StillStopsTheTunnel()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.StartCloseRelease = _ => throw new TaskSchedulerException("no thread");

        // Act
        var closing = Record.Exception(rig.Dispose);

        // Assert
        Assert.Null(closing);
        Assert.Equal(0, rig.Service.Disables);
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Dispose_SendsTheReleaseFromItsOwnThread_NotThePool()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());

        // Act
        rig.Dispose();

        // Assert
        Assert.False(rig.Service.DisabledOnPoolThread);
    }

    [Fact]
    public async Task Dispose_WhenTheReleaseCannotReachTheService_StillStopsTheTunnel()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Service.DisableFailure = new HttpRequestException("connection refused");

        // Act
        var closing = Record.Exception(rig.Dispose);

        // Assert
        Assert.Null(closing);
        Assert.Equal(1, rig.Service.Disables);
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Dispose_WhenTheServiceNeverAnswersTheRelease_GivesUpAndStillStopsTheTunnelAndTheExit()
    {
        // Arrange
        var rig = new Rig(_fixture, closeBudget: TimeSpan.FromMilliseconds(50));
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Service.DisableHangs = true;

        // Act
        var closing = Record.Exception(rig.Dispose);

        // Assert
        Assert.Null(closing);
        Assert.True(rig.Service.Current!.Enabled);
        rig.Tunnel.Verify(t => t.StopAsync(), Times.AtLeastOnce);
        rig.Exit.Verify(e => e.StopAsync(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Dispose_WithARefreshInFlight_DoesNotLetItReclaimTheReleasedClaim()
    {
        // Arrange — a poll is mid-read when the app closes; the read answers after the release.
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());
        var enablesBefore = rig.Service.Enables;
        rig.Service.GetHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = rig.Sut.RefreshAsync();
        await rig.Service.GetHeld.Task;

        // Act
        var closing = Task.Run(rig.Dispose);
        await Task.Delay(100);
        rig.Service.GetHold.SetResult();
        await closing;
        await Record.ExceptionAsync(() => refresh);

        // Assert
        Assert.Equal(enablesBefore, rig.Service.Enables);
        Assert.False(rig.Service.Current!.Enabled);
        Assert.Equal(1, rig.Service.Disables);
    }

    [Fact]
    public async Task Dispose_CalledTwice_ReleasesOnceAndDoesNotThrow()
    {
        // Arrange
        var rig = new Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(Conf());

        // Act
        rig.Dispose();
        var second = Record.Exception(rig.Dispose);

        // Assert
        Assert.Null(second);
        Assert.Equal(1, rig.Service.Disables);
    }

    [Fact]
    public async Task OwnerCloses_AnotherDeviceThatCannotSupplySeesNoLiveExitAtItsNextPoll_WithoutAnyGrace()
    {
        // Arrange
        var service = new FakeLocalService();
        var owner = new Rig(_fixture, service: service);
        await owner.Sut.SupplyProfileAsync(Conf());
        using var adopter = new Rig(_fixture, canSupply: false, service: service);
        await adopter.Sut.SetEnabledAsync(true);
        var adopterWasConnected = adopter.Sut.Enabled;

        // Act
        owner.Dispose();
        await adopter.Sut.RefreshAsync();

        // Assert
        Assert.True(adopterWasConnected);
        Assert.False(service.Current!.Enabled);
        Assert.False(VpnCoordinator.HasLiveExit(service.Current));
        Assert.Equal(VpnConnectionState.Reconnecting, adopter.Sut.ConnectionState);
        Assert.Equal(0, adopter.Service.TakeoverEnables);
    }
    [Fact]
    public async Task SwitchOn_WhileAnotherClaimIsNotReady_ShowsAPlainWaitWithoutTheExitIdentityAndTakesOverAtTheGrace()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Current = OtherDeviceExit() with { ExitReady = false, TunnelToken = null };

        // Act
        await rig.Sut.SupplyProfileAsync(Conf());
        var waitingStatus = rig.Sut.Status;
        var enablesWhileWaiting = rig.Service.Enables;
        rig.Time.Advance(VpnCoordinator.StaleClaimGrace - TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();
        var enablesJustBeforeGrace = rig.Service.Enables;
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal("VPN is on. Waiting for the exit: 0 s of 30 s; traffic is blocked.", waitingStatus);
        Assert.Equal(0, enablesWhileWaiting);
        Assert.Equal(0, enablesJustBeforeGrace);
        Assert.Equal(1, rig.Service.TakeoverEnables);
    }

    [Fact]
    public async Task SwitchOn_WhileAnotherClaimIsNotReady_AndTheServiceReleasesItFirst_TakesTheExitAtTheNextPollNotAtTheClientsOwnGrace()
    {
        // Arrange — the service already waited part of its own grace: this device's clock must not add a second full one.
        using var rig = new Rig(_fixture);
        rig.Service.Current = OtherDeviceExit() with { ExitReady = false, TunnelToken = null };
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Time.Advance(TimeSpan.FromSeconds(10));

        // Act
        rig.Service.Current = WithProfile();
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(1, rig.Service.Enables);
        Assert.Equal(0, rig.Service.TakeoverEnables);
        Assert.True(rig.Service.Current!.Enabled);
    }

    [Fact]
    public async Task SwitchOn_WhileAnotherClaimIsNotReady_TheClockReachingTheGraceWakesThePollLoopAndTakesOverWithoutAnyoneRefreshing()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Current = OtherDeviceExit() with { ExitReady = false, TunnelToken = null };
        await rig.Sut.SupplyProfileAsync(Conf());
        rig.Sut.Start();
        rig.Time.Advance(VpnCoordinator.StaleClaimGrace - TimeSpan.FromSeconds(1));
        var takeoversBeforeTheDeadline = rig.Service.TakeoverEnables;

        // Act
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 500 && rig.Service.TakeoverEnables == 0; i++)
        {
            await Task.Delay(10);
        }

        // Assert
        Assert.Equal(0, takeoversBeforeTheDeadline);
        Assert.Equal(1, rig.Service.TakeoverEnables);
    }

    [Fact]
    public async Task SwitchOn_WhileAnotherClaimIsNotReady_TheStatusCountsUpTowardTheGraceAtEachPoll()
    {
        // Arrange
        using var rig = new Rig(_fixture);
        rig.Service.Current = OtherDeviceExit() with { ExitReady = false, TunnelToken = null };
        await rig.Sut.SupplyProfileAsync(Conf());

        // Act
        rig.Time.Advance(TimeSpan.FromSeconds(12));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal("VPN is on. Waiting for the exit: 12 s of 30 s; traffic is blocked.", rig.Sut.Status);
        Assert.Equal(0, rig.Service.Enables);
    }
    [Fact]
    public async Task SwitchOn_WhileAnotherClaimIsReadyAndLive_IsRespectedAndNeverTakenOverEvenPastTheGrace()
    {
        // Arrange
        using var rig = new Rig(_fixture, canSupply: false);
        rig.Service.Current = OtherDeviceExit();
        await rig.Sut.SetEnabledAsync(true);

        // Act
        rig.Time.Advance(VpnCoordinator.StaleClaimGrace * 3);
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal(0, rig.Service.Enables);
        Assert.Equal(0, rig.Service.Disables);
    }
}
