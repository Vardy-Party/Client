using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;

namespace VardyParty.Hosting;

/// <summary>
/// Polls the Auth0 API helper catalog and offers same-machine LocalService updates.
/// </summary>
public sealed class LocalServiceUpdateService : ILocalServiceUpdateService, IDisposable
{
    public const string HttpClientName = "LocalServiceHelperApi";

    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DefaultHealthProbeTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan DefaultHealthProbeInterval = TimeSpan.FromSeconds(2);

    // Long enough for someone to answer an administrator or password prompt.
    private static readonly TimeSpan DefaultApplyTimeout = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _http;
    private readonly ILocalLanPlayService _localService;
    private readonly ILocalServicePackageApplier _applier;
    private readonly IOptions<APISettings> _api;
    private readonly ILogger<LocalServiceUpdateService> _logger;
    private readonly DesktopUpdatePlatform? _platform;
    private readonly ILocalServiceTrust? _trust;
    private Timer? _timer;
    private int _started;
    private int _checking;

    public LocalServiceUpdateService(
        IHttpClientFactory http,
        ILocalLanPlayService localService,
        ILocalServicePackageApplier applier,
        IOptions<APISettings> api,
        ILogger<LocalServiceUpdateService> logger,
        ILocalServiceTrust? trust = null)
    {
        _trust = trust;
        _http = http;
        _localService = localService;
        _applier = applier;
        _api = api;
        _logger = logger;
        _platform = DesktopUpdatePolicy.DetectPlatform();
        HealthProbeTimeout = DefaultHealthProbeTimeout;
        HealthProbeInterval = DefaultHealthProbeInterval;
        ApplyTimeout = DefaultApplyTimeout;
    }

    /// <summary>Test seam: how long the apply step may run without the new version appearing.</summary>
    internal TimeSpan ApplyTimeout { get; set; }

    /// <summary>Test seam: post-apply /health wait budget.</summary>
    internal TimeSpan HealthProbeTimeout { get; set; }

    /// <summary>Test seam: delay between post-apply /health probes.</summary>
    internal TimeSpan HealthProbeInterval { get; set; }

    public LocalServiceUpdateOffer? Offer { get; private set; }

    public event Action<LocalServiceUpdateOffer?>? OfferChanged;

    public event Action<string>? ApplyFailed;

    public event Action<LocalServiceUpdateStage>? StageChanged;

    public void Start()
    {
        // Match GitHubDesktopUpdateService: arm the timer whenever the platform is supported.
        // CanApply is re-checked on each tick so a late LocalService install still gets offers.
        if (_platform is null || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _timer = new Timer(OnTick, null, FirstCheckDelay, PollInterval);
    }

    public async Task InstallAsync(LocalServiceUpdateOffer offer, CancellationToken cancellationToken)
    {
        var apiBase = _api.Value.HeadlessBaseUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(apiBase))
        {
            throw new InvalidOperationException("Api:HeadlessBaseUrl is not configured.");
        }

        var downloadUrl = apiBase + offer.DownloadPath;
        if (!LocalServiceUpdatePolicy.IsAllowedApiDownloadUrl(downloadUrl, apiBase))
        {
            throw new InvalidOperationException("LocalService update download URL is not the configured API host.");
        }

        // Root installs this file on Linux, so it goes in a new folder only this user can write (0700). A fixed
        // name under the shared temp folder could be created, and the file swapped, by another local account.
        var destDir = Directory.CreateTempSubdirectory("vardyparty-localservice-").FullName;
        var dest = Path.Combine(destDir, offer.AssetFileName);
        _logger.LogInformation(
            "Downloading LocalService update {Version} to {Path}",
            offer.Version,
            dest);

        StageChanged?.Invoke(LocalServiceUpdateStage.Downloading);
        Task apply;
        try
        {
            var client = _http.CreateClient(HttpClientName);
            await using (var remote = await client.GetStreamAsync(downloadUrl, cancellationToken).ConfigureAwait(false))
            await using (var local = File.Create(dest))
            {
                await CopyCappedAsync(remote, local, cancellationToken).ConfigureAwait(false);
            }

            StageChanged?.Invoke(LocalServiceUpdateStage.Installing);
            apply = _applier.ApplyAsync(dest, offer, cancellationToken);
        }
        catch
        {
            DeleteDownload(destDir);
            throw;
        }

        // The package call may never return although the new service is already running (Client#376), so the
        // version is watched while it runs. It is not cancelled: cancelling could stop a deployment half way.
        var applied = await WaitForApplyAsync(apply, offer, cancellationToken).ConfigureAwait(false);
        if (applied == ApplyOutcome.TimedOut)
        {
            // It may still be reading the file, so that goes when the call ends. ApplyFailed publishes the text.
            _ = apply.ContinueWith(
                finished =>
                {
                    LogLateFailure(finished);
                    DeleteDownload(destDir);
                },
                TaskScheduler.Default);
            var message = $"Local Service {offer.Version} did not finish installing. If a permission or password prompt is still open, close it.";
            _logger.LogWarning("{Message}", message);
            ApplyFailed?.Invoke(message);
            return;
        }

        DeleteDownload(destDir);
        if (applied == ApplyOutcome.VersionSeen)
        {
            _ = apply.ContinueWith(LogLateFailure, TaskScheduler.Default);
            // Only now is what the app remembered about the old service out of date.
            _localService.InvalidateHealthCache();
        }

        if (applied == ApplyOutcome.Returned)
        {
            await apply.ConfigureAwait(false);
            StageChanged?.Invoke(LocalServiceUpdateStage.Restarting);
            if (!await WaitForVersionAsync(offer.Version, cancellationToken, offer.FirstInstall).ConfigureAwait(false))
            {
                // ApplyFailed already published the user-facing text; do not throw
                // so HomeViewModel does not race a generic SetError over it.
                return;
            }
        }

        Offer = null;
        OfferChanged?.Invoke(null);
    }

    public void Dispose() => _timer?.Dispose();

    private void DeleteDownload(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove the downloaded LocalService package");
        }
    }

    private async void OnTick(object? _)
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0)
        {
            return;
        }

        try
        {
            await CheckAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LocalService helper catalog check failed");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    internal async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (_platform is null)
        {
            ClearOffer();
            return;
        }

        var update = _applier.CanApply(_platform.Value);
        if (!update && !_applier.CanInstall(_platform.Value))
        {
            ClearOffer();
            return;
        }

        var baseUrl = await _localService.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        // An update needs the service on this machine. A first install is only for a device that finds none
        // anywhere: a refused certificate means one is there, and a pinned one means this device has one that is
        // off or away (Menu > Reset trusted local-service forgets it).
        var offered = update
            ? LocalServiceUpdatePolicy.IsSameMachineHost(baseUrl)
            : string.IsNullOrWhiteSpace(baseUrl) && _trust is not { IsPinned: true } && _trust?.LastRefusal is null;
        if (!offered)
        {
            ClearOffer();
            return;
        }

        var installed = update
            ? await _localService.GetDiscoveredServiceVersionAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var client = _http.CreateClient(HttpClientName);
        var catalog = await client.GetFromJsonAsync<HelpersCatalogResponse>(
                LocalServiceUpdatePolicy.CatalogPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (catalog is null)
        {
            return;
        }

        var offer = LocalServiceUpdatePolicy.SelectOffer(catalog, installed, _platform.Value);
        if (offer is not null && !update)
        {
            offer = offer with { FirstInstall = true };
        }

        if (Equals(Offer, offer))
        {
            return;
        }

        Offer = offer;
        OfferChanged?.Invoke(offer);
        if (offer is not null)
        {
            _logger.LogInformation(
                "LocalService {Kind} available: {Version} (installed {Installed})",
                offer.FirstInstall ? "install" : "update",
                offer.Version,
                installed ?? (offer.FirstInstall ? "(none)" : "(unknown)"));
        }
    }

    private void ClearOffer()
    {
        if (Offer is null)
        {
            return;
        }

        Offer = null;
        OfferChanged?.Invoke(null);
    }

    /// <summary>
    /// Polls LocalService until <c>/health</c> reports <paramref name="expected"/>.
    /// Busts the LAN health cache each iteration so a warm pre-apply version cannot
    /// look like a failed apply within the 90s probe window.
    /// </summary>
    /// <returns><see langword="true"/> when the expected version was observed.</returns>
    internal async Task<bool> WaitForVersionAsync(
        string expected,
        CancellationToken cancellationToken,
        bool firstInstall = false)
    {
        var deadline = DateTime.UtcNow + HealthProbeTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsReportingAsync(expected, firstInstall, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            await Task.Delay(HealthProbeInterval, cancellationToken).ConfigureAwait(false);
        }

        var message = firstInstall
            ? $"Local Service {expected} has not answered after installing."
            : $"LocalService did not report version {expected} after the update.";
        _logger.LogWarning("{Message}", message);
        ApplyFailed?.Invoke(message);
        return false;
    }

    private enum ApplyOutcome
    {
        Returned,
        VersionSeen,
        TimedOut,
    }

    private async Task<ApplyOutcome> WaitForApplyAsync(
        Task apply,
        LocalServiceUpdateOffer offer,
        CancellationToken cancellationToken)
    {
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seen = WatchForVersionAsync(offer, watching.Token);
        var gaveUp = Task.Delay(ApplyTimeout, watching.Token);
        var first = await Task.WhenAny(apply, seen, gaveUp).ConfigureAwait(false);
        await watching.CancelAsync().ConfigureAwait(false);
        if (first == apply)
        {
            return ApplyOutcome.Returned;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return first == seen && seen.IsCompletedSuccessfully ? ApplyOutcome.VersionSeen : ApplyOutcome.TimedOut;
    }

    private async Task WatchForVersionAsync(LocalServiceUpdateOffer offer, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(HealthProbeInterval, cancellationToken).ConfigureAwait(false);
            try
            {
                // Peek only: the app goes on using the old service while the installer runs or waits at a prompt.
                var version = await _localService.PeekServiceVersionAsync(cancellationToken).ConfigureAwait(false);
                if (IsExpected(version, offer.Version))
                {
                    return;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The service is stopped while its package is replaced.
                _logger.LogDebug(ex, "LocalService version probe failed while installing");
            }
        }
    }

    private async Task<bool> IsReportingAsync(string expected, bool firstInstall, CancellationToken cancellationToken)
    {
        _localService.InvalidateHealthCache();
        if (firstInstall)
        {
            // Nothing was known before, so look for the new service before asking its version.
            await _localService.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        }

        var version = await _localService.GetDiscoveredServiceVersionAsync(cancellationToken).ConfigureAwait(false);
        return IsExpected(version, expected);
    }

    private bool IsExpected(string? version, string expected)
    {
        if (string.IsNullOrWhiteSpace(version)
            || !string.Equals(version.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _logger.LogInformation("LocalService is now reporting {Version}", version);
        return true;
    }

    private void LogLateFailure(Task apply)
    {
        if (apply.Exception is { } failure)
        {
            _logger.LogWarning(failure, "The LocalService install call failed after it was no longer waited for");
        }
    }

    private static async Task CopyCappedAsync(System.IO.Stream remote, System.IO.Stream local, CancellationToken cancellationToken)
    {
        var remaining = DesktopUpdateDownload.MaxAssetBytes;
        var buffer = new byte[81920];
        while (true)
        {
            var read = await remote.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            remaining -= read;
            if (remaining < 0)
            {
                throw new InvalidOperationException("LocalService update asset exceeds the download size cap.");
            }

            await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }
}
