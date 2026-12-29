using System.Net;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using VardyParty.Ports;

namespace VardyParty.Streaming;

/// <summary>
/// Watches the LAN local-service. The check never waits for the VPN: the link is on the LAN. Around a start or a
/// return to the app, while the VPN is still coming up, a check that got no answer is retried and not yet reported
/// (Client#454). Checks and warnings stop while the app is in the background.
/// </summary>
public sealed class LocalLanServiceAvailabilityMonitor(
    ILocalLanPlayService localLanPlayService,
    ILogger<LocalLanServiceAvailabilityMonitor> logger,
    ILocalServiceTrust? trust = null,
    IVpnCoordinator? vpn = null,
    TimeProvider? timeProvider = null) : ILocalLanServiceAvailabilityMonitor, IDisposable
{
    private static readonly TimeSpan VerificationInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UnavailableFastInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnavailableNormalInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UnavailableFastWindow = TimeSpan.FromMinutes(1);

    /// <summary>How soon a check held back for a connecting VPN is tried again.</summary>
    internal static readonly TimeSpan VpnSettlingInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The longest a start or a return holds back "unavailable" for a connecting VPN. A VPN that never connects
    /// must not hide a local-service that is really gone.
    /// </summary>
    internal static readonly TimeSpan VpnSettlingLimit = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly BehaviorSubject<string?> _warningSubject = new(null);
    private readonly BehaviorSubject<bool> _foundSubject = new(false);
    private readonly object _gate = new();
    private TaskCompletionSource _wake = NewWake();
    private CancellationTokenSource? _check;
    private bool _foreground = true;
    private DateTimeOffset _resumedAt;
    private CancellationTokenSource? _cts;
    private int _started;

    private enum CheckResult
    {
        Available,
        Unavailable,
        VpnSettling,
        Discarded
    }

    public IObservable<string?> WarningStream => _warningSubject.AsObservable();

    public IObservable<bool> FoundStream => _foundSubject.AsObservable();

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

        lock (_gate)
            _resumedAt = _time.GetUtcNow();

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    public void SetForeground(bool foreground)
    {
        lock (_gate)
        {
            if (_foreground == foreground)
                return;

            _foreground = foreground;
            // A check that started on the other side of this change answers for a different time.
            _check?.Cancel();

            if (foreground)
            {
                _resumedAt = _time.GetUtcNow();
                // Connection failures this monitor's client counted before the return start again from none.
                localLanPlayService.ForgetConnectionFailures();
                _warningSubject.OnNext(null);
            }

            _wake.TrySetResult();
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _warningSubject.Dispose();
        _foundSubject.Dispose();
    }

    private async Task MonitorLoopAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset? unavailableSince = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            Task wake;
            CancellationTokenSource? check = null;
            lock (_gate)
            {
                if (_wake.Task.IsCompleted)
                {
                    _wake = NewWake();
                    unavailableSince = null;
                }

                wake = _wake.Task;
                if (_foreground)
                    check = _check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            }

            if (check is null)
            {
                await wake.WaitAsync(cancellationToken);
                continue;
            }

            var result = await VerifyAndPublishAsync(check.Token);
            lock (_gate)
            {
                _check = null;
                check.Dispose();
            }

            var now = _time.GetUtcNow();
            if (result == CheckResult.Discarded)
                continue;

            if (result == CheckResult.Unavailable)
                unavailableSince ??= now;
            else
                unavailableSince = null;

            var nextDelay = result == CheckResult.VpnSettling
                ? VpnSettlingInterval
                : GetNextDelay(result == CheckResult.Available, unavailableSince, now);

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(Task.Delay(nextDelay, _time, delayCts.Token), wake);
            await delayCts.CancelAsync();
        }
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TimeSpan GetNextDelay(bool isAvailable, DateTimeOffset? unavailableSince, DateTimeOffset now)
    {
        if (isAvailable || unavailableSince == null)
            return VerificationInterval;

        var unavailableFor = now - unavailableSince.Value;
        return unavailableFor < UnavailableFastWindow ? UnavailableFastInterval : UnavailableNormalInterval;
    }

    /// <summary>The VPN is wanted and still on its way up, shortly after a start or a return.</summary>
    private bool IsVpnSettling()
    {
        if (vpn is not { WantsVpn: true }
            || vpn.ConnectionState == VpnConnectionState.Connected
            || vpn.PhaseStatus.Phase == VpnPhase.Failed)
        {
            return false;
        }

        lock (_gate)
            return _time.GetUtcNow() - _resumedAt < VpnSettlingLimit;
    }

    /// <summary>Publishes only while this check is still the current one.</summary>
    private bool Publish(CancellationToken check, bool found, string? warning)
    {
        lock (_gate)
        {
            if (check.IsCancellationRequested)
                return false;

            _foundSubject.OnNext(found);
            _warningSubject.OnNext(warning);
            return true;
        }
    }

    private async Task<CheckResult> VerifyAndPublishAsync(CancellationToken cancellationToken)
    {
        // Read before the check as well: the VPN may connect while a check that started too early is running.
        var settlingAtStart = IsVpnSettling();
        try
        {
            var available = await localLanPlayService.IsAvailableAsync(cancellationToken);
            var capable = available && await localLanPlayService.SupportsComputeHostAsync(cancellationToken);

            if (localLanPlayService.UsesRemoteCompute || available)
            {
                return Publish(cancellationToken, capable, null) ? CheckResult.Available : CheckResult.Discarded;
            }

            var refused = localLanPlayService.LastHealthStatus switch
            {
                HttpStatusCode.Unauthorized =>
                    "Local service requires authentication. Sign in to enable local stream playback.",
                HttpStatusCode.Forbidden =>
                    "Local service access denied. Stream viewer permission required.",
                // Client#294: it is there but was refused (certificate changed, plain HTTP only): say that.
                _ => trust?.RefusalBanner()
            };

            // A refusal is a real answer. No answer while the VPN is still coming up is not reported yet.
            if (refused is null && (settlingAtStart || IsVpnSettling()))
                return CheckResult.VpnSettling;

            var warning = refused
                          ?? "Local service unavailable. Ensure VardyParty Local Service is running on your LAN.";
            return Publish(cancellationToken, capable, warning) ? CheckResult.Unavailable : CheckResult.Discarded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CheckResult.Discarded;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[LocalLanMonitor] Availability verification failed");
            if (settlingAtStart || IsVpnSettling())
                return CheckResult.VpnSettling;

            return Publish(cancellationToken, false, "Unable to verify local service availability right now.")
                ? CheckResult.Unavailable
                : CheckResult.Discarded;
        }
    }
}
