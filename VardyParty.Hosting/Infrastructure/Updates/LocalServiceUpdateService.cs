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
    }

    /// <summary>Test seam: post-apply /health wait budget.</summary>
    internal TimeSpan HealthProbeTimeout { get; set; }

    /// <summary>Test seam: delay between post-apply /health probes.</summary>
    internal TimeSpan HealthProbeInterval { get; set; }

    public LocalServiceUpdateOffer? Offer { get; private set; }

    public event Action<LocalServiceUpdateOffer?>? OfferChanged;

    public event Action<string>? ApplyFailed;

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

        try
        {
            var client = _http.CreateClient(HttpClientName);
            await using (var remote = await client.GetStreamAsync(downloadUrl, cancellationToken).ConfigureAwait(false))
            await using (var local = File.Create(dest))
            {
                await CopyCappedAsync(remote, local, cancellationToken).ConfigureAwait(false);
            }

            await _applier.ApplyAsync(dest, offer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteDownload(destDir);
        }

        if (!await WaitForVersionAsync(offer.Version, cancellationToken, offer.FirstInstall).ConfigureAwait(false))
        {
            // ApplyFailed already published the user-facing text; do not throw
            // so HomeViewModel does not race a generic SetError over it.
            return;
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
            _localService.InvalidateHealthCache();
            if (firstInstall)
            {
                // Nothing was known before, so look for the new service before asking its version.
                await _localService.GetServiceBaseUrlAsync(cancellationToken).ConfigureAwait(false);
            }

            var version = await _localService.GetDiscoveredServiceVersionAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(version)
                && string.Equals(version.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("LocalService is now reporting {Version}", version);
                return true;
            }

            await Task.Delay(HealthProbeInterval, cancellationToken).ConfigureAwait(false);
        }

        var message = firstInstall
            ? $"Local Service {expected} was installed but has not answered yet."
            : $"LocalService did not report version {expected} after the update.";
        _logger.LogWarning("{Message}", message);
        ApplyFailed?.Invoke(message);
        return false;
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
