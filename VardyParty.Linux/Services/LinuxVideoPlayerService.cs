using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;

namespace VardyParty.Linux.Services;

/// <summary>
/// LibVLC playback for the Linux head.
///
/// Rendering surface: with the EmbeddedLinuxVideo build switch ON (the
/// default), playback composites INSIDE the app window — LinuxHomePage
/// hosts a VideoHostView (Avalonia Image) and hands this service an
/// <see cref="AcquireFramePresenterAsync"/> delegate. LibVLC software
/// callbacks (RV32) paint that Image so MAUI chrome can overlay the
/// picture. If the presenter cannot be acquired the service logs once and
/// falls back — for that playback session — to the pre-feature behaviour:
/// no callbacks attached, libvlc opens its own native video window. With
/// the switch OFF the standalone-window path is the only one compiled in.
///
/// UI-thread invariant (field failure: under WSL a wedged libvlc froze the
/// whole app — the Close button was unclickable): NO libvlc call ever runs on
/// the caller's thread. Init, attach/play, stop and dispose all run as worker
/// ops with timeouts (<see cref="RunVlcOpAsync"/>); an op that does not
/// complete in time marks the whole LibVLC+MediaPlayer pair ABANDONED — never
/// awaited, never touched again (the hung thread leaks with it) — and the
/// next play builds a fresh pair. Close (<see cref="StopPlayback"/>)
/// completes the session immediately and tears libvlc down fire-and-forget,
/// so the Close control stays responsive even mid-wedge.
///
/// WSL hardening: under WSL (/proc/version contains "microsoft") — or with
/// VARDYPARTY_LINUX_VLC_SAFE=1 — libvlc gets conservative options:
/// software decode, Pulse aout (WSLg), no hardware probing. In-window
/// compositing uses <c>--vout=vmem</c> (never <c>--vout=x11</c>, which
/// fights the callback path). The switch-off build pins X11 vout.
/// Safe under xvfb too. Audio is never disabled (<c>--no-audio</c> is not
/// an option); see <see cref="LinuxPlatformProbe.BuildLibVlcOptions"/>.
/// SoundFlow yields the Pulse device before Play so libvlc can own it.
///
/// LibVLC initialisation never blocks startup: <see cref="WarmUp"/> runs it on a worker right
/// after the home page is wired (so the first-run plugin scan is done before the first stream),
/// and the first PlayVideoAsync joins that same single-flight init (<see cref="LibVlcInitGate{T}"/>).
/// Machines without libvlc installed (or headless CI) get a logged error and a
/// "Video player unavailable" playback result instead of a startup crash.
/// </summary>
public class LinuxVideoPlayerService : INativeVideoPlayerService, IDisposable
{
    /// <summary>Slow-init warning threshold (the init is NOT cut off here).</summary>
    private static readonly TimeSpan InitSlowAfter = TimeSpan.FromSeconds(15);
    /// <summary>
    /// How long a play waits for libvlc to finish starting. A cold first start scans every plugin
    /// through the snap's FUSE mount (about 10 s measured on an idle WSL box, more under load).
    /// </summary>
    private static readonly TimeSpan InitHardCap = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);
    /// <summary>Pulse/PipeWire settle after SoundFlow yield before LibVLC opens pulse.</summary>
    private static readonly TimeSpan UiSoundHandoffSettle = TimeSpan.FromMilliseconds(75);

    private readonly ILogger<LinuxVideoPlayerService> _logger;
    private readonly IStreamSwitchingService _switching;
    private readonly IStreamHealthReporter _healthReporter;
    private readonly LinuxHlsLocalProxy? _hlsProxy;
    private readonly IPlaybackPlaylistProcessor? _playlistProcessor;
    private readonly PlaybackSessionController _session = CreateSession();
    private readonly DecodedPictureSizeSettler _pictureSizeSettler = new();
    private Timer? _pictureTickTimer;
    private SwitchBackRunner? _switchBack;
    private readonly ISwitchBackProbe? _switchBackProbe;
    private readonly DelegatingMediaEngine _engine = new();
    private readonly PlaybackPoolCommandActions _pool;
    private readonly IDisposable _indexSubscription;
    private VlcSession? _current;
    private int _nextVlcGeneration;
    private Media? _currentMedia;
    private long _demuxFailureGeneration = -1;
    private TaskCompletionSource<PlaybackResult>? _playbackTcs;
    private Func<Task>? _onNextStreamRequested;
    private bool _isBuffering;
    private float _bufferCachePercent;
    private readonly LibVlcInitSlot<VlcSession> _initSlot;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _playInitCts;
    private int _closeCount;
    private volatile bool _disposed;
    private string? _initUnavailableDetail;
    private string? _refererUrl;
    private IReadOnlyDictionary<string, string>? _requestHeaders;

    private const string LinuxBrowserUserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
    private Timer? _metricsTimer;
    private Timer? _stallTickTimer;
    private string? _playbackTitle;
    private string? _playbackLeague;
    private string? _playbackHomeTeam;
    private string? _playbackAwayTeam;
    private bool _isNextStreamRequestInProgress;
    /// <summary>True while Next/Prev attach is in flight — video-info omits telemetry/URLs.</summary>
    public bool StreamSwitchInProgress { get; private set; }
    private int _pictureFormatGenerationAtSwitch;
    private bool _playerResolutionTrusted = true;
    /// <summary>
    /// When true, <see cref="CurrentStreamIndexChanged"/> must not re-attach —
    /// the session command path already owns Attach (same as Windows/Android).
    /// </summary>
    private bool _suppressIndexDrivenSwitch;
    private bool _playbackFailed;

    /// <summary>Session snapshot for chrome content-state sync (Opening / Recovering / Playing).</summary>
    public PlaybackSessionSnapshot SessionSnapshot => _session.Snapshot;

    /// <summary>True after an engine Error until the next Ready / fresh attach.</summary>
    public bool PlaybackFailed => _playbackFailed;

    public event EventHandler<bool>? BufferingStateChanged;
    public event EventHandler<bool>? PlaybackVisibilityChanged;
    /// <summary>Raised when <see cref="StreamSwitchInProgress"/> flips so chrome can refresh immediately.</summary>
    public event EventHandler? StreamSwitchChromeChanged;
    /// <summary>Raised when attach / ready / error / recover flags change for chrome SetContentState.</summary>
    public event EventHandler? PlaybackLifecycleChanged;

    public PlaybackResult? LastPlaybackResult { get; private set; }

    /// <summary>
    /// One LibVLC+MediaPlayer generation. Ops serialize on <see cref="OpGate"/>;
    /// a timed-out op flips <see cref="Abandoned"/> and the pair is never
    /// touched again (disposal included — a wedged libvlc that won't die is
    /// leaked deliberately, not awaited).
    /// </summary>
    private sealed class VlcSession
    {
        public required int Generation { get; init; }
        public required LibVLC LibVlc { get; init; }
        public required MediaPlayer Player { get; init; }
        public SemaphoreSlim OpGate { get; } = new(1, 1);
        public volatile bool Abandoned;
        public EventHandler<LogEventArgs>? LogHandler;
        public LibVlcSoftwareFrameSink? FrameSink;
    }

    public LinuxVideoPlayerService(
        ILogger<LinuxVideoPlayerService> logger,
        IStreamSwitchingService switching,
        ResolveFreshPlaybackUrlAsync resolveFresh,
        IStreamHealthReporter healthReporter,
        IHttpClientFactory? httpClientFactory = null,
        IPlaybackPlaylistProcessor? playlistProcessor = null,
        IPlaylistReloadRecoveryStrategy? playlistReload = null,
        ISwitchBackProbe? switchBackProbe = null)
    {
        _logger = logger;
        _switchBackProbe = switchBackProbe;
        _switching = switching;
        _healthReporter = healthReporter;
        _playlistProcessor = playlistProcessor;
        if (httpClientFactory is not null)
        {
            _hlsProxy = new LinuxHlsLocalProxy(
                httpClientFactory.CreateClient(VardyParty.Hosting.PlaybackHttpClients.Media),
                logger,
                playlistReload,
                _session.PlayedSegments);
            if (_playlistProcessor is not null)
                _hlsProxy.SetPlaylistTransform(_playlistProcessor.Process);
        }
        _pool = new PlaybackPoolCommandActions(
            _session,
            _switching,
            resolveFresh,
            AttachPoolUrl,
            ApplyPlaybackCommand,
            ClearMeasuredPicture);
        _initSlot = new LibVlcInitSlot<VlcSession>(CreateInitGate, vlc => vlc.Abandoned);
        _engine.EngineEvent += (_, engineEvent) => DispatchEngine(engineEvent);
        _engine.MetricsHandler = GetCurrentMetrics;
        _engine.AttachHandler = AttachLibVlcAsync;
        // Orchestrator Next only advances the pool index; Windows/Android re-attach
        // from this subscription. Without it Linux updates Stream N/M chrome and
        // leaves LibVLC on the previous URL (audio blip then black player).
        _indexSubscription = _switching.CurrentStreamIndexChanged.Subscribe(_ =>
            TrySwitchToCurrentStream());
    }

#if EMBEDDED_LINUX_VIDEO
    private int _embeddedVlcGeneration = -1;
    private bool _isEmbedded;

    /// <summary>
    /// Set by LinuxHomePage: shows the playback panel and returns the
    /// hosted <see cref="IVideoFramePresenter"/> (UI thread) so software
    /// callbacks can be attached before Play. Null (or a failed/timed-out
    /// call) means no composited surface, and nothing is played.
    /// </summary>
    public Func<Task<IVideoFramePresenter?>>? AcquireFramePresenterAsync { get; set; }

    /// <summary>
    /// Raised after a clean stop: the host may clear the composited frame.
    /// </summary>
    public event Action? DetachSurfaceRequested;

    /// <summary>
    /// Raised when a libvlc pair is abandoned as wedged: the host parks the
    /// current VideoHostView and builds a fresh host for the next session.
    /// The Image path does not detach a native drawable, but a new presenter
    /// still avoids presenting into a poisoned generation.
    /// </summary>
    public event Action? SurfacePoisoned;

    /// <summary>True = video composites in-window; false = standalone libvlc window.</summary>
    public event EventHandler<bool>? EmbeddingStateChanged;

    private void SetEmbeddingActive(bool active)
    {
        if (_isEmbedded == active)
        {
            return;
        }

        _isEmbedded = active;
        try
        {
            EmbeddingStateChanged?.Invoke(this, active);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxVideoPlayerService] EmbeddingStateChanged handler failed");
        }
    }

    /// <summary>
    /// Acquire the composited Avalonia presenter and attach software-frame
    /// callbacks. False means no picture can be shown: the instance is pinned to
    /// vmem, so libvlc's own window would play sound only (Client#252). Never
    /// throws; never blocks the UI thread (the host delegate dispatches
    /// internally). Does not poll XWindow — callback vout has no native drawable.
    /// </summary>
    private async Task<bool> TryEmbedSurfaceAsync(VlcSession vlc)
    {
        if (_embeddedVlcGeneration == vlc.Generation)
        {
            SetEmbeddingActive(true);
            return true; // callbacks already attached for this player (stream switch)
        }

        var (presenter, failure) = await LinuxSurfacePolicy.AcquireAsync(
            AcquireFramePresenterAsync, LinuxSurfacePolicy.PresenterWait);
        if (presenter != null)
        {
            try
            {
                var attached = await RunVlcOpAsync(vlc, "attach-frame-sink", AttachTimeout, () =>
                {
                    vlc.FrameSink?.Dispose();
                    var present = LinuxPlatformProbe.ResolveSoftwarePresentLimits(
                        UseConservativeVlcOptions);
                    var sink = new LibVlcSoftwareFrameSink(
                        presenter,
                        maxFrameWidth: present.MaxFrameWidth,
                        minPresentIntervalMs: present.MinPresentIntervalMs);
                    sink.Attach(vlc.Player);
                    vlc.FrameSink = sink;
                });

                if (attached && !vlc.Abandoned)
                {
                    _embeddedVlcGeneration = vlc.Generation;
                    _logger.LogInformation(
                        "[LinuxVideoPlayerService] Composited frame sink attached (generation {Generation})",
                        vlc.Generation);
                    SetEmbeddingActive(true);
                    return true;
                }

                failure = attached
                    ? "the libvlc session was abandoned while attaching the frame sink"
                    : "attaching the software-frame sink did not complete";
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        }

        _logger.LogWarning(
            "[LinuxVideoPlayerService] In-window compositing unavailable ({Reason}); not playing without a picture",
            failure);
        SetEmbeddingActive(false);
        return false;
    }
#endif

    /// <summary>Game title shown in the video-info panel (Home vs Away).</summary>
    public string? PlaybackTitle => _playbackTitle;

    /// <summary>
    /// Latest LibVLC buffering cache percent (0–100). Updated from Buffering events;
    /// stays at the last value between events (typically 100 while stably playing).
    /// </summary>
    public int? BufferPercent =>
        _bufferCachePercent > 0 || _isBuffering
            ? (int)Math.Clamp(Math.Round(_bufferCachePercent), 0, 100)
            : null;

    public string? PlaybackLeague => _playbackLeague;

    public string? PlaybackHomeTeam => _playbackHomeTeam;

    public string? PlaybackAwayTeam => _playbackAwayTeam;

    /// <summary>
    /// Invokes the orchestrator-supplied next-stream callback (same path as
    /// session SwitchPoolToNext). Used by the Avalonia playback chrome.
    /// </summary>
    public async Task RequestNextStreamAsync()
    {
        if (_onNextStreamRequested is null || _isNextStreamRequestInProgress)
            return;

        _isNextStreamRequestInProgress = true;
        try
        {
            await _onNextStreamRequested();
        }
        finally
        {
            _isNextStreamRequestInProgress = false;
        }
    }

    /// <summary>User Previous — pool rotate; index subscription attaches the URL.</summary>
    public void RequestPreviousStream()
    {
        if (_switching.GetHealthyStreams().Count <= 1)
        {
            return;
        }

        _pool.SwitchPoolToPrevious();
    }

    /// <summary>
    /// Index-driven attach after Next/Previous pool rotate (Windows
    /// <c>TrySwitchToCurrentStreamAsync</c> / Android <c>TrySwitchToCurrentStream</c>).
    /// </summary>
    private void TrySwitchToCurrentStream(bool force = false)
        => _ = TrySwitchToCurrentStreamAsync(force);

    private void ClearMeasuredPicture()
    {
        _pictureFormatGenerationAtSwitch = _current?.FrameSink?.FormatGeneration ?? 0;
        _playerResolutionTrusted = false;
        _pictureSizeSettler.Reset();
    }

    private void SetStreamSwitchInProgress(bool value)
    {
        if (value)
        {
            ClearMeasuredPicture();
        }
        if (StreamSwitchInProgress == value)
            return;
        StreamSwitchInProgress = value;
        try { StreamSwitchChromeChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _logger.LogDebug(ex, "[LinuxVideoPlayerService] StreamSwitchChromeChanged failed"); }
        RaisePlaybackLifecycleChanged();
    }

    private void RaisePlaybackLifecycleChanged()
    {
        try { PlaybackLifecycleChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _logger.LogDebug(ex, "[LinuxVideoPlayerService] PlaybackLifecycleChanged failed"); }
    }

    private async Task TrySwitchToCurrentStreamAsync(bool force)
    {
        if (_suppressIndexDrivenSwitch)
        {
            return;
        }

        // First healthy chip publishes index 0 before PlayVideoAsync runs — attaching
        // here races the orchestrator attach (Stop tears pulse, second Play fails).
        // Only follow index changes while a PlayVideoAsync session is active.
        if (_playbackTcs is null)
        {
            return;
        }

        try
        {
            // Plan before looking at the URL: Next hands a one-shot row over with none, to be
            // resolved here.
            var current = _switching.GetCurrentStream();
            var plan = PlaybackUrlReusePolicy.PlanSwitch(current, DateTimeOffset.UtcNow, _switching.CurrentWantsVpn, _switching.CurrentExit);
            if (plan.Kind == PlaybackSwitchKind.None)
            {
                return;
            }

            var url = current!.ResolvedM3U8Url;
            if (plan.Kind == PlaybackSwitchKind.ResolveFresh)
            {
                // Make-before-break: LibVLC keeps the current stream while the one-shot
                // row re-/plays (or takes its warm URL); failure puts the index back.
                // No in-player overlay on Linux - status goes to the log.
                _logger.LogInformation(
                    "[LinuxVideoPlayerService] One-shot switch to {Channel} ({Reason})",
                    current?.Stream?.Channel ?? "(unknown)",
                    plan.Reason);
                SetStreamSwitchInProgress(true);
                try
                {
                    await _pool.SwitchToCurrentAsync(
                        force: false,
                        status => _logger.LogInformation("[LinuxVideoPlayerService] {Status}", status),
                        revert =>
                        {
                            _suppressIndexDrivenSwitch = true;
                            try { revert(); }
                            finally { _suppressIndexDrivenSwitch = false; }
                        }).ConfigureAwait(false);
                }
                finally
                {
                    SetStreamSwitchInProgress(false);
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            if (!force &&
                string.Equals(_session.Snapshot.CurrentUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // LibVLC often never raises Playing on the vmem/HLS path, so the
            // session stays IsPreparing and CanAttach rejects the new URL.
            // Index-driven switches already compared URLs — force the attach.
            // Keep scrub true until Ready/Error (DispatchEngine) so video-info can
            // sample Switching; clear immediately when attach was rejected.
            SetStreamSwitchInProgress(true);
            _logger.LogInformation(
                "[LinuxVideoPlayerService] Switching playback source (force={Force}) to {Channel}",
                true,
                current?.Stream?.Channel ?? "(unknown)");
            if (current is not null)
                ApplyRequestContext(PlaybackRowRequestContext.ForRow(current));
            AttachViaSession(url, usedCachedUrl: false, force: true);
            if (!_session.Snapshot.IsPreparing)
                SetStreamSwitchInProgress(false);
        }
        catch (Exception ex)
        {
            SetStreamSwitchInProgress(false);
            _logger.LogError(ex, "[LinuxVideoPlayerService] Stream switch failed");
        }
    }

    /// <summary>
    /// Close control. UI-thread safe by construction: completes the playback
    /// session immediately (overlay hides, orchestrator unblocks) and tears
    /// libvlc down on a worker with a timeout — a stop that wedges is
    /// abandoned, never awaited, so Close is always prompt.
    /// </summary>
    public void StopPlayback()
    {
        _logger.LogInformation("[LinuxVideoPlayerService] Close requested (t={Timestamp:HH:mm:ss.fff})", DateTime.UtcNow);
        EndPlayback(new PlaybackResult
        {
            Success = true,
            Message = "User closed playback"
        });
    }

    private void EndPlayback(PlaybackResult closed)
    {
        // Close ends a pending "waiting for libvlc to start" at once (the init keeps running).
        Interlocked.Increment(ref _closeCount);
        Interlocked.Exchange(ref _playInitCts, null).TryCancelSafe();
        _switchBack?.Stop();
        StopPictureTick();
        StopStallTick();
        StopMetricsLoop();
        LastPlaybackResult = closed;
        PlaybackVisibilityChanged?.Invoke(this, false);
        _playbackTcs?.TrySetResult(closed);

        var vlc = _current;
        if (vlc == null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var stopped = await RunVlcOpAsync(vlc, "stop", StopTimeout, () => vlc.Player.Stop());
            _logger.LogInformation(
                "[LinuxVideoPlayerService] Close teardown {Outcome} (t={Timestamp:HH:mm:ss.fff})",
                stopped ? "completed" : "abandoned (libvlc wedged)", DateTime.UtcNow);
#if EMBEDDED_LINUX_VIDEO
            _embeddedVlcGeneration = -1;
            if (stopped)
            {
                try
                {
                    DetachSurfaceRequested?.Invoke();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[LinuxVideoPlayerService] DetachSurfaceRequested handler failed");
                }
            }
#endif
        });
    }

    /// <summary>
    /// Runs one libvlc operation on a worker thread, serialized per session,
    /// bounded by <paramref name="timeout"/>. On timeout the session is
    /// abandoned (see <see cref="AbandonSession"/>) and false returns — the
    /// hung op is left running unobserved, per the "abandoned, not awaited"
    /// invariant. Never call libvlc directly from anywhere else.
    /// </summary>
    private async Task<bool> RunVlcOpAsync(VlcSession vlc, string opName, TimeSpan timeout, Action op)
    {
        if (vlc.Abandoned)
        {
            return false;
        }

        var work = Task.Run(async () =>
        {
            if (!await vlc.OpGate.WaitAsync(timeout))
            {
                throw new TimeoutException($"libvlc op gate not acquired for '{opName}'");
            }

            try
            {
                if (vlc.Abandoned)
                {
                    throw new OperationCanceledException("session abandoned");
                }

                op();
            }
            finally
            {
                vlc.OpGate.Release();
            }
        });

        var winner = await Task.WhenAny(work, Task.Delay(timeout));
        if (winner != work)
        {
            AbandonSession(vlc, opName, timeout);
            _ = work.ContinueWith(
                t => _logger.LogWarning(
                    "[LinuxVideoPlayerService] Abandoned libvlc op '{Op}' eventually completed ({Status})",
                    opName, t.Status),
                TaskContinuationOptions.ExecuteSynchronously);
            return false;
        }

        try
        {
            await work;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            AbandonSession(vlc, opName, timeout);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[LinuxVideoPlayerService] libvlc op '{Op}' failed", opName);
            return false;
        }
    }

    private void AbandonSession(VlcSession vlc, string opName, TimeSpan timeout)
    {
        if (vlc.Abandoned)
        {
            return;
        }

        vlc.Abandoned = true;
        _logger.LogError(
            "[LinuxVideoPlayerService] libvlc op '{Op}' did not complete within {TimeoutSeconds}s — abandoning this libvlc instance (generation {Generation}); the next play builds a fresh one",
            opName, timeout.TotalSeconds, vlc.Generation);

        if (ReferenceEquals(_current, vlc))
        {
            _current = null;
        }

#if EMBEDDED_LINUX_VIDEO
        if (_embeddedVlcGeneration == vlc.Generation)
        {
            _embeddedVlcGeneration = -1;
        }

        try
        {
            SurfacePoisoned?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxVideoPlayerService] SurfacePoisoned handler failed");
        }
#endif
    }

    /// <summary>
    /// Conservative libvlc options are the WSL default (field failure: a
    /// wedged hardware/vout probe froze playback) and the
    /// VARDYPARTY_LINUX_VLC_SAFE=1 override; also safe under xvfb.
    /// </summary>
    private static bool UseConservativeVlcOptions => LinuxPlatformProbe.UseConservativeVlcOptions;

    private string[] BuildVlcOptions()
    {
#if EMBEDDED_LINUX_VIDEO
        var options = LinuxPlatformProbe.BuildLibVlcOptions(
            UseConservativeVlcOptions,
            Environment.GetEnvironmentVariable(LinuxPlatformProbe.AudioOutputVariableName),
            callbackVout: true);
#else
        var options = LinuxPlatformProbe.BuildLibVlcOptions();
#endif
        var aout = LinuxPlatformProbe.ResolveAudioOutputModule();
        if (UseConservativeVlcOptions)
        {
            _logger.LogInformation(
                "[LinuxVideoPlayerService] Conservative libvlc options active (WSL={IsWsl}, forced={Forced}): software decode, vout={Vout}, aout={Aout}; {AudioEnv}",
                LinuxPlatformProbe.IsWsl, LinuxPlatformProbe.ForceSafeVlcOptions,
#if EMBEDDED_LINUX_VIDEO
                "vmem/callbacks",
#else
                "x11",
#endif
                aout, LinuxPlatformProbe.DescribeAudioEnvironment());
        }
        else
        {
            _logger.LogInformation(
                "[LinuxVideoPlayerService] libvlc aout={Aout} vout={Vout}; {AudioEnv}",
                aout,
#if EMBEDDED_LINUX_VIDEO
                "vmem/callbacks",
#else
                "default",
#endif
                LinuxPlatformProbe.DescribeAudioEnvironment());
        }

        return options;
    }

    /// <summary>
    /// Unmute + volume only. Do NOT call <c>SetAudioOutput</c> here: aout is
    /// already pinned via <c>--aout=</c> in <see cref="BuildVlcOptions"/>.
    /// Calling SetAudioOutput before Play loads pulse early; the mandatory
    /// Stop() before a new Media then logs "removing module pulse" and has
    /// cancelled the adaptive demuxer on WSL (Cancellation 0x8).
    /// </summary>
    private static void ConfigureAudioOutput(MediaPlayer player)
    {
        try
        {
            player.Mute = false;
            player.Volume = 100;
        }
        catch
        {
        }
    }

    /// <summary>
    /// After Playing: keep unmuted, and if no audio track is selected pick the
    /// first real track (Id &gt;= 0). LibVLC occasionally starts with track -1
    /// (silent picture) until the user toggles audio.
    /// </summary>
    private void EnsurePlaybackAudio(MediaPlayer player)
    {
        try
        {
            player.Mute = false;
            player.Volume = 100;

            var selected = player.AudioTrack;
            var descriptions = player.AudioTrackDescription;
            if (selected >= 0 || descriptions is null || descriptions.Length == 0)
            {
                _logger.LogInformation(
                    "[LinuxVideoPlayerService] Playback audio state: mute={Mute}, volume={Volume}, audioTrack={Track}, tracks={TrackCount}",
                    player.Mute, player.Volume, selected, descriptions?.Length ?? 0);
                return;
            }

            TrackDescription? first = null;
            foreach (var track in descriptions)
            {
                if (track.Id >= 0)
                {
                    first = track;
                    break;
                }
            }

            if (first is null)
            {
                _logger.LogWarning(
                    "[LinuxVideoPlayerService] Playback has no selectable audio track (mute={Mute}, volume={Volume})",
                    player.Mute, player.Volume);
                return;
            }

            if (!player.SetAudioTrack(first.Value.Id))
            {
                _logger.LogWarning(
                    "[LinuxVideoPlayerService] SetAudioTrack({TrackId}) failed; mute={Mute}, volume={Volume}",
                    first.Value.Id, player.Mute, player.Volume);
                return;
            }

            _logger.LogInformation(
                "[LinuxVideoPlayerService] Selected audio track {TrackId} ({Name}); mute={Mute}, volume={Volume}",
                first.Value.Id, first.Value.Name, player.Mute, player.Volume);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxVideoPlayerService] EnsurePlaybackAudio failed");
        }
    }

    /// <summary>
    /// Lazy libvlc bring-up; returns null (never throws) when libvlc is unavailable or the wait was
    /// cancelled. The work is single-flight (<see cref="LibVlcInitGate{T}"/>): a slow first start
    /// (cold plugin scan on the snap's FUSE mount) is waited out up to <see cref="InitHardCap"/>
    /// instead of being cut off at 15 s and disabling playback for the run. A pair that was
    /// abandoned as wedged is replaced by a fresh init (<see cref="LibVlcInitSlot{T}"/>).
    /// <see cref="_initUnavailableDetail"/> says why null was returned, unless
    /// <paramref name="cancellationToken"/> fired (the viewer left; the init keeps running).
    /// </summary>
    private async Task<VlcSession?> EnsureSessionAsync(CancellationToken cancellationToken, bool warmUp = false)
    {
        var existing = _current;
        if (existing is { Abandoned: false })
        {
            return existing;
        }

        var result = await _initSlot.WaitAsync(
            InitSlowAfter,
            InitHardCap,
            (stage, elapsed) => _logger.LogWarning(
                "[LinuxVideoPlayerService] LibVLC is still initialising after {ElapsedSeconds:0}s (in: {Stage}). A first start can scan every libvlc plugin; waiting up to {CapSeconds:0}s",
                elapsed.TotalSeconds, stage, InitHardCap.TotalSeconds),
            cancellationToken).ConfigureAwait(false);

        // Not an error to report when only warming up: the user may never play on this machine.
        var failureLevel = warmUp ? Microsoft.Extensions.Logging.LogLevel.Information : Microsoft.Extensions.Logging.LogLevel.Error;
        switch (result.Status)
        {
            case LibVlcInitStatus.Ready:
                _initUnavailableDetail = null;
                return result.Value;
            case LibVlcInitStatus.Cancelled:
                return null;
            case LibVlcInitStatus.Failed:
                _initUnavailableDetail =
                    $"libvlc could not be initialized ({result.Detail}). Install VLC (libvlc) and try again.";
                _logger.Log(failureLevel,
                    "[LinuxVideoPlayerService] Failed to initialize LibVLC (in: {Stage}): {Detail} — is the system libvlc installed (e.g. apt install vlc)?",
                    result.Stage, result.Detail);
                return null;
            default:
                _initUnavailableDetail =
                    $"libvlc did not finish starting within {InitHardCap.TotalSeconds:0}s (stuck in: {result.Stage}). Restart the app; if this keeps happening, report it.";
                _logger.Log(failureLevel,
                    "[LinuxVideoPlayerService] LibVLC initialisation did not complete within {CapSeconds:0}s (stuck in: {Stage}) — video playback is unavailable until it finishes",
                    InitHardCap.TotalSeconds, result.Stage);
                return null;
        }
    }

    private LibVlcInitGate<VlcSession> CreateInitGate()
    {
        var generation = Interlocked.Increment(ref _nextVlcGeneration);
        return new LibVlcInitGate<VlcSession>(step =>
        {
            step("Core.Initialize (loading libvlc)");
            Core.Initialize();
            LinuxPlatformProbe.TryApplyPulseLatencyHint();
            step("new LibVLC (plugin scan)");
            var libVlc = new LibVLC(BuildVlcOptions());
            step("new MediaPlayer");
            var player = new MediaPlayer(libVlc);
            ConfigureAudioOutput(player);
            var vlc = new VlcSession { Generation = generation, LibVlc = libVlc, Player = player };
            if (_disposed)
            {
                // App shutdown while the init was still running: nobody will ever use this pair.
                player.Dispose();
                libVlc.Dispose();
                throw new ObjectDisposedException(nameof(LinuxVideoPlayerService));
            }

            AttachLibVlcDiagnostics(vlc);
            vlc.Player.Playing += OnPlaying;
            vlc.Player.Buffering += OnBuffering;
            vlc.Player.EncounteredError += OnEncounteredError;
            vlc.Player.EndReached += OnEndReached;
            _current = vlc;
            _logger.LogInformation(
                "[LinuxVideoPlayerService] LibVLC initialized successfully (generation {Generation})", generation);
            return vlc;
        });
    }

    /// <summary>
    /// Starts libvlc bring-up in the background right after the app is up, so the first-run plugin
    /// scan is finished (or well under way) before the first stream opens. Never throws; a failure
    /// is logged at Information here and reported when playback is first requested.
    /// </summary>
    public void WarmUp()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureSessionAsync(_lifetimeCts.Token, warmUp: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[LinuxVideoPlayerService] LibVLC warm-up failed");
            }
        });
    }

    public async Task<PlaybackResult> PlayVideoAsync(
        // ReSharper disable once InconsistentNaming
        string m3u8Url,
        string refererUrl,
        string title,
        Func<Task>? onNextStreamRequested = null,
        string? league = null,
        string? homeTeam = null,
        string? awayTeam = null,
        IReadOnlyDictionary<string, string>? requestHeaders = null)
    {
        _logger.LogInformation("[LinuxVideoPlayerService] Playing video: {Title}", title);
        _logger.LogInformation("[LinuxVideoPlayerService] URL: {Url}", m3u8Url);
        _logger.LogInformation("[LinuxVideoPlayerService] Referer: {Referer}", refererUrl);

        _playbackTitle = title;
        _playbackLeague = league;
        _playbackHomeTeam = homeTeam;
        _playbackAwayTeam = awayTeam;

        // Close, Next-away or app exit cancels this wait; the init itself keeps running.
        var closesAtStart = Volatile.Read(ref _closeCount);
        var playInit = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        Interlocked.Exchange(ref _playInitCts, playInit).TryCancelSafe();
        VlcSession? session;
        bool waitCancelled;
        try
        {
            session = await EnsureSessionAsync(playInit.Token);
        }
        finally
        {
            // Out of the field first: after this StopPlayback can no longer reach (and cancel) the source
            // we are about to dispose; one that took it earlier is still caught by the close counter.
            Interlocked.CompareExchange(ref _playInitCts, null, playInit);
            // Close at the same instant libvlc became ready still wins: no playback after Close.
            waitCancelled = playInit.IsCancellationRequested || Volatile.Read(ref _closeCount) != closesAtStart;
            playInit.Dispose();
        }

        if (waitCancelled)
        {
            // The viewer left while libvlc was still starting (or just as it became ready): not an
            // engine verdict, and nothing may start playing after Close.
            LastPlaybackResult = PlaybackResult.Completed(PlaybackCloseReasons.UserClosed);
            return LastPlaybackResult;
        }

        if (session == null)
        {
            return PlaybackResult.PlayerUnavailable(
                _initUnavailableDetail ?? "libvlc could not be initialized. Install VLC (libvlc) and try again.");
        }

        _onNextStreamRequested = onNextStreamRequested;
        _playbackTcs = new TaskCompletionSource<PlaybackResult>();
        _refererUrl = refererUrl;
        _requestHeaders = requestHeaders;

        try
        {
            _session.Reset();
            AttachViaSession(m3u8Url);
            var result = await _playbackTcs.Task;
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[LinuxVideoPlayerService] Error during playback");
            var failed = new PlaybackResult
            {
                Success = false,
                Message = $"Playback error: {ex.Message}"
            };
            LastPlaybackResult = failed;
            PlaybackVisibilityChanged?.Invoke(this, false);
            return failed;
        }
    }

    private void DispatchEngine(MediaEngineEvent engineEvent)
    {
        try
        {
            _session.SetHealthyStreamCount(_switching.GetHealthyStreams().Count);
            ApplyPlaybackCommand(PlaybackCommand.FromEffects(_session.Handle(engineEvent)));
            if (engineEvent.Kind == MediaEngineEventKind.Error)
                _playbackFailed = true;
            else if (engineEvent.Kind == MediaEngineEventKind.Ready)
                _playbackFailed = false;
            // Cached switch leaves StreamSwitchInProgress set across AttachViaSession;
            // end scrub when the attach settles or fails so video-info is not stuck.
            if (StreamSwitchInProgress
                && (engineEvent.Kind == MediaEngineEventKind.Ready
                    || engineEvent.Kind == MediaEngineEventKind.Error))
            {
                SetStreamSwitchInProgress(false);
                // No software-frame sink means no FormatGeneration bump — Ready
                // is the best confirm we have. With a sink, wait for a new format.
                if (engineEvent.Kind == MediaEngineEventKind.Ready
                    && _current?.FrameSink is null)
                    _playerResolutionTrusted = true;
            }
            else
            {
                RaisePlaybackLifecycleChanged();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[LinuxVideoPlayerService] DispatchEngine failed ({Kind})", engineEvent.Kind);
        }
    }

    /// <summary>
    /// Pool attaches (fresh /play, warm URL, retry) carry the row's new Referer/headers.
    /// </summary>
    private void AttachPoolUrl(string url, bool usedCachedUrl, bool force)
    {
        ApplyRequestContextForUrl(url);
        AttachViaSession(url, usedCachedUrl, force);
    }

    /// <summary>
    /// Every attach (switch, revert, retry) sends the headers of the row whose URL is attached
    /// (<see cref="PlaybackRowRequestContext"/>, as Windows and Android); a URL of no pool row
    /// keeps the current ones. Before round 13 a row with no headers / Referer kept the
    /// previous stream's, and the LibVLC attach always took the CURRENT row's (a revert to the
    /// last good stream sent the failed row's Referer).
    /// </summary>
    private void ApplyRequestContextForUrl(string url)
        => ApplyRequestContext(PlaybackRowRequestContext.ForUrl(
            _switching,
            url,
            new PlaybackRequestContext(_refererUrl ?? string.Empty, _requestHeaders)));

    private void ApplyRequestContext(PlaybackRequestContext context)
    {
        _refererUrl = context.Referer;
        _requestHeaders = context.Headers;
    }

    private void AttachViaSession(string url, bool usedCachedUrl = false, bool force = false)
    {
        _session.SetHealthyStreamCount(_switching.GetHealthyStreams().Count);
        _playbackFailed = false;
        var effects = _session.BeginAttach(url, usedCachedUrl, force);
        if (_stallTickTimer is null)
            StartStallTick();
        if (effects.Count > 0 && effects[0].Kind == PlaybackEffectKind.None)
        {
            _logger.LogWarning(
                "[LinuxVideoPlayerService] Attach rejected ({Reason}) url={Url} preparing={Preparing}",
                effects[0].Reason,
                url,
                _session.Snapshot.IsPreparing);
        }

        ApplyPlaybackCommand(PlaybackCommand.FromEffects(effects));
        RaisePlaybackLifecycleChanged();
    }

    private SwitchBackRunner EnsureSwitchBackRunner()
        => _switchBack ??= SwitchBackRunner.Create(
            _session,
            _switching,
            _switchBackProbe,
            settledHeight: () => _pictureSizeSettler.Published?.Height,
            runOnUi: SwitchBackRunner.Dispatch(action => Avalonia.Threading.Dispatcher.UIThread.Post(action)),
            log: msg => _logger.LogInformation("{Message}", msg));

    private void ApplyPlaybackCommand(PlaybackCommand cmd)
    {
        PlaybackCommandExecutor.Apply(cmd, new LinuxPlaybackCommandHost(this));
    }

    private sealed class LinuxPlaybackCommandHost(LinuxVideoPlayerService player) : IPlaybackCommandHost
    {
        public void BeginIndexSwitchSuppression() => player._suppressIndexDrivenSwitch = true;

        public void EndIndexSwitchSuppression() => player._suppressIndexDrivenSwitch = false;

        public void ClearCurrentResolvedUrl() => player._pool.ClearCurrentResolvedUrl();

        public void RemoveCurrentFromPool() => player._pool.RemoveCurrentFromPool();

        public void SyncHealthyStreamCount() => player._pool.SyncHealthyStreamCount();

        public void ReportFailed(string? reason)
        {
            player._logger.LogWarning("[LinuxVideoPlayerService] Stream failed: {Reason}", reason);
            _ = player._healthReporter.ReportPlaybackErrorAsync(
                player.CurrentHealthReportUrl(),
                player._refererUrl,
                player.CurrentHealthStreamName(),
                error: reason);
        }

        public void ReportDeclined(string? reason)
        {
            player._logger.LogWarning("[LinuxVideoPlayerService] Stream declined: {Reason}", reason);
            _ = player._healthReporter.ReportPlaybackErrorAsync(
                player.CurrentHealthReportUrl(),
                player._refererUrl,
                player.CurrentHealthStreamName(),
                error: reason);
        }

        public void ReportWorking()
        {
            player._logger.LogInformation("[LinuxVideoPlayerService] Stream established");
            _ = player._healthReporter.ReportPlaybackStartedAsync(
                player.CurrentHealthReportUrl(),
                player._refererUrl,
                player.CurrentHealthStreamName(),
                metrics: player.GetCurrentMetrics());
        }

        public void MarkEstablished()
        {
            // Session established flag is owned by PlaybackSessionController.Handle(Ready).
        }

        public void RaiseBuffering(bool isBuffering)
        {
            player.BufferingStateChanged?.Invoke(player, isBuffering);
            if (isBuffering)
            {
                _ = player._healthReporter.ReportBufferingAsync(
                    player.CurrentHealthReportUrl(),
                    player._refererUrl,
                    player.CurrentHealthStreamName(),
                    metrics: player.GetCurrentMetrics());
            }
        }

        public void Attach(string url, bool isRevert)
        {
            if (isRevert)
                player._logger.LogWarning("[LinuxVideoPlayerService] Reverting to last good stream: {Url}", url);
            player.ApplyRequestContextForUrl(url);
            _ = player._engine.AttachAsync(url, player._requestHeaders);
        }

        public void RevertPoolIndexTo(string url) => player._pool.RevertIndexToPlayingUrl(url);

        public void AttachCurrentAfterRemove() => _ = player._pool.AttachCurrentFromPoolAsync();

        public void RetryFreshResolve() => _ = player._pool.RetryFreshResolveAsync();

        /// <summary>Off-thread with timeout — command dispatch may run on a libvlc event thread (reentrant Stop deadlocks libvlc) or the UI thread.</summary>
        public void StopEngine()
        {
            if (player._current is { Abandoned: false } vlc)
            {
                _ = player.RunVlcOpAsync(vlc, "stop-engine", StopTimeout, () => vlc.Player.Stop());
            }
        }

        public void CloseSession(string reason)
        {
            var result = PlaybackResult.Completed(reason, true);
            player.LastPlaybackResult = result;
            player.PlaybackVisibilityChanged?.Invoke(player, false);
            player._playbackTcs?.TrySetResult(result);
        }

        public void SwitchPoolToNext()
        {
            if (player._onNextStreamRequested != null)
                _ = player._onNextStreamRequested();
        }

        public void SwitchPoolToPrevious() => player._pool.SwitchPoolToPrevious();

        public void NotifyApplyFailed(Exception exception)
            => player._logger.LogWarning(exception, "[LinuxVideoPlayerService] ApplyPlaybackCommand failed");

        public void ConsiderSwitchBack(PlaybackCommand cmd)
            => player.EnsureSwitchBackRunner().Consider(cmd);
    }

    private async Task AttachLibVlcAsync(
        string m3u8Url,
        IReadOnlyDictionary<string, string>? requestHeaders,
        CancellationToken cancellationToken)
    {
        var generation = _session.Snapshot.AttachGeneration;
        var playback = _playbackTcs?.Task;

        // Yield SoundFlow before LibVLC session create/Play so Pulse is free
        // when --aout=pulse opens (PlaybackAudioSession + probe docs).
        PlaybackVisibilityChanged?.Invoke(this, true);

        // Pulse/PipeWire can still hold the sink briefly after miniaudio
        // Dispose. Settle here (async, attach path) — never inside
        // IUiSoundPlayer.YieldDevice, which visibility handlers may call on UI.
        await Task.Delay(UiSoundHandoffSettle, cancellationToken);

        var vlc = await EnsureSessionAsync(cancellationToken);
        if (vlc == null)
        {
            PlaybackVisibilityChanged?.Invoke(this, false);
            _engine.Raise(MediaEngineEvent.Error(generation, "LibVLC is not initialized"));
            return;
        }

#if EMBEDDED_LINUX_VIDEO
        // Show the in-app surface first, attach software-frame callbacks, then
        // play — callbacks must be set before the vout is created or libvlc
        // opens its own window.
        var surfaced = await TryEmbedSurfaceAsync(vlc);

        // The wait can be seconds long: after Close, another open or another switch, this
        // attach no longer speaks for what is on screen.
        if (!LinuxSurfacePolicy.StillWanted(
                playback, _playbackTcs?.Task, generation, _session.Snapshot.AttachGeneration))
        {
            return;
        }

        if (!surfaced)
        {
            // Not a verdict on the stream: stop, tell the viewer, and try again on the next open.
            EndPlayback(LinuxSurfacePolicy.NoPictureResult());
            return;
        }
#endif

        // The row whose URL this is (not the current row: a revert attaches the last good
        // one), with UA / Referer / Origin filled in by the shared rule.
        var context = PlaybackRowRequestContext.ForUrl(
            _switching,
            m3u8Url,
            new PlaybackRequestContext(_refererUrl ?? string.Empty, requestHeaders));
        _refererUrl = context.Referer;
        var resolvedHeaders = PlaybackRequestHeaders.ForContext(context, LinuxBrowserUserAgent);
        requestHeaders = resolvedHeaders;
        var referer = ResolveHeader(requestHeaders, "referer") ?? _refererUrl;
        var userAgent = ResolveHeader(requestHeaders, "user-agent") ?? LinuxBrowserUserAgent;
        var origin = ResolveHeader(requestHeaders, "origin");

        // LibVLC's C HTTP stack cannot use DualStack/DoH and prefers AAAA on
        // WSL (Network is unreachable). Play through a loopback proxy so .NET
        // fetches playlists/segments and VLC only opens 127.0.0.1.
        var playUrl = m3u8Url;
        var playViaProxy = false;
        if (_hlsProxy is not null && _hlsProxy.TryStart())
        {
            try
            {
                _hlsProxy.SetPlaybackHeaders(requestHeaders, referer);
                _hlsProxy.SetRewrittenSegments(_switching.GetCurrentStream()?.RewrittenSegments);
                playUrl = _hlsProxy.Wrap(m3u8Url, PlaylistReloadRowName.ForUrl(_switching, m3u8Url)).AbsoluteUri;
                playViaProxy = true;
                // So a stream left during a reload outage can be returned to.
                _session.TrackPlaylistReload(_hlsProxy.CurrentPlaylistSession());
                _logger.LogInformation(
                    "[LinuxVideoPlayerService] HLS via loopback proxy {ProxyUrl} (origin {Origin})",
                    playUrl,
                    m3u8Url);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[LinuxVideoPlayerService] HLS proxy wrap failed; falling back to direct CDN URL");
            }
        }

        var attached = await RunVlcOpAsync(vlc, "attach-play", AttachTimeout, () =>
        {
            var previousMedia = _currentMedia;
            _currentMedia = null;

            // Stop only when something is actually loaded — Stop() on a fresh
            // MediaPlayer tears down aout ("removing module pulse") and has
            // raced the next Play's adaptive demux on WSL.
            if (previousMedia != null || vlc.Player.IsPlaying || vlc.Player.Media != null)
            {
                vlc.Player.Stop();
            }

            previousMedia?.Dispose();

            var media = new Media(vlc.LibVlc, new Uri(playUrl));
            foreach (var option in LinuxPlatformProbe.BuildPlaybackMediaOptions(
                         UseConservativeVlcOptions,
                         playViaProxy ? null : referer,
                         userAgent,
                         playViaProxy ? null : origin))
            {
                media.AddOption(option);
            }

            ConfigureAudioOutput(vlc.Player);
            _currentMedia = media;
            vlc.Player.Play(media);
        });

        if (!attached)
        {
            _engine.Raise(MediaEngineEvent.Error(generation, "libvlc attach did not complete (instance abandoned)"));
            return;
        }

        _logger.LogInformation("[LinuxVideoPlayerService] Requested LibVLC attach for {Url}", m3u8Url);
        _ = WatchAttachProgressAsync(generation, m3u8Url, cancellationToken);
    }

    /// <summary>
    /// If Playing never fires, Video Info still says "Playing" (chrome label)
    /// with pending metrics. Probe LibVLC state and fail the attempt so the
    /// session can advance instead of sitting on a black screen.
    /// </summary>
    private async Task WatchAttachProgressAsync(
        long generation,
        string m3u8Url,
        CancellationToken cancellationToken)
    {
        try
        {
            var deadline = DateTime.UtcNow + PlaybackPolicy.NoVideoTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                if (_session.Snapshot.AttachGeneration != generation)
                    return;

                var playing = _current is { Abandoned: false } session && session.Player.IsPlaying;
                if (!playing)
                    continue;

                if (_session.Snapshot.IsPreparing)
                {
                    _logger.LogInformation(
                        "[LinuxVideoPlayerService] LibVLC is playing without a Playing event; treating as Ready ({Url})",
                        m3u8Url);
                    RaiseReadyFromCurrentPlayer();
                }

                return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_session.Snapshot.AttachGeneration != generation)
        {
            return;
        }

        var vlc = _current;
        if (vlc is not { Abandoned: false })
        {
            return;
        }

        try
        {
            if (vlc.Player.IsPlaying)
            {
                if (_session.Snapshot.IsPreparing)
                    RaiseReadyFromCurrentPlayer();
                return;
            }

            var mediaState = vlc.Player.Media?.State.ToString() ?? "(no media)";
            _logger.LogWarning(
                "[LinuxVideoPlayerService] No Playing event after attach; player.IsPlaying={IsPlaying}, media.State={MediaState}, url={Url}",
                vlc.Player.IsPlaying,
                mediaState,
                m3u8Url);
            _engine.Raise(MediaEngineEvent.Error(
                generation,
                $"LibVLC did not start playback (media state {mediaState})"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxVideoPlayerService] Attach watchdog failed");
        }
    }

    private void RaiseReadyFromCurrentPlayer()
    {
        if (_current is { Abandoned: false } vlc)
            EnsurePlaybackAudio(vlc.Player);

        PlaybackVisibilityChanged?.Invoke(this, true);
        SetBufferingState(false);
        _engine.Raise(MediaEngineEvent.Ready(_session.Snapshot.AttachGeneration));
        StartMetricsLoop();
        StartPictureTick();
        ProbeVideo();
    }

    private static PlaybackSessionController CreateSession()
    {
        var session = new PlaybackSessionController();
        session.EnableVideoConfirmation();
        return session;
    }

    private static string? ResolveHeader(IReadOnlyDictionary<string, string>? headers, string name)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        foreach (var pair in headers)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return null;
    }

    /// <summary>Player events fire on libvlc threads; ignore anything from a superseded/abandoned player.</summary>
    private bool IsCurrentPlayer(object? sender) =>
        _current is { Abandoned: false } vlc && ReferenceEquals(vlc.Player, sender);

    private void OnPlaying(object? sender, EventArgs e)
    {
        if (!IsCurrentPlayer(sender))
        {
            return;
        }

        _logger.LogInformation("[LinuxVideoPlayerService] Playback started");
        _bufferCachePercent = 100f;
        RaiseReadyFromCurrentPlayer();
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        if (!IsCurrentPlayer(sender))
        {
            return;
        }

        var isBuffering = e.Cache < 100f;
        _bufferCachePercent = e.Cache;
        _logger.LogDebug("[LinuxVideoPlayerService] Buffering: {Percentage}%", e.Cache);
        SetBufferingState(isBuffering);
        _engine.Raise(MediaEngineEvent.Buffering(_session.Snapshot.AttachGeneration, isBuffering));
    }

    private void OnEncounteredError(object? sender, EventArgs e)
    {
        if (!IsCurrentPlayer(sender))
        {
            return;
        }

        _logger.LogError("[LinuxVideoPlayerService] Playback error encountered");
        StopPictureTick();
        StopMetricsLoop();
        _engine.Raise(MediaEngineEvent.Error(_session.Snapshot.AttachGeneration, "Stream playback failed"));
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        if (!IsCurrentPlayer(sender))
        {
            return;
        }

        _logger.LogInformation("[LinuxVideoPlayerService] Playback ended");
        StopPictureTick();
        StopStallTick();
        StopMetricsLoop();
        _engine.Raise(MediaEngineEvent.Ended(_session.Snapshot.AttachGeneration));
        PlaybackVisibilityChanged?.Invoke(this, false);
        _playbackTcs?.TrySetResult(PlaybackResult.SuccessResult("Playback completed"));
    }

    private void SetBufferingState(bool isBuffering)
    {
        if (_isBuffering != isBuffering)
        {
            _isBuffering = isBuffering;
            BufferingStateChanged?.Invoke(this, isBuffering);
        }
    }

    /// <summary>Crowd-health key: the pool row's catalog URL, not the CDN embed referer.</summary>
    private string? CurrentHealthReportUrl()
        => StreamHealthIdentity.ResolvePlaybackReportIdentity(
            _switching.GetCurrentStream(), _session.Snapshot.CurrentUrl, _refererUrl).StreamUrl;

    private string? CurrentHealthStreamName()
    {
        var stream = _switching.GetCurrentStream()?.Stream;
        return stream == null ? null : StreamHealthIdentity.GetStreamName(stream);
    }

    /// <summary>
    /// True once the current attach has produced a new picture format (or Ready
    /// when there is no software-frame sink). False during and after a switch
    /// until then, so the previous stream's size cannot flash on the overlay.
    /// </summary>
    public bool IsPlayerResolutionTrusted()
    {
        if (_playerResolutionTrusted)
            return true;

        var generation = _current?.FrameSink?.FormatGeneration ?? 0;
        if (generation > _pictureFormatGenerationAtSwitch)
        {
            _playerResolutionTrusted = true;
            return true;
        }

        return false;
    }

    public PlaybackMetrics? GetCurrentMetrics()
    {
        var vlc = _current;
        if (vlc is not { Abandoned: false } || !vlc.Player.IsPlaying)
        {
            return null;
        }

        try
        {
            var media = vlc.Player.Media ?? _currentMedia;
            if (media == null)
            {
                return null;
            }

            var resolutionTrusted = IsPlayerResolutionTrusted();
            (int Width, int Height)? resolution = null;
            int? framerate = null;
            int? trackBitrateKbps = null;
            string? videoCodec = null;

            foreach (var track in media.Tracks)
            {
                if (track.TrackType != TrackType.Video)
                    continue;

                var video = track.Data.Video;
                if (resolutionTrusted && video.Width > 0 && video.Height > 0)
                    resolution = ((int)video.Width, (int)video.Height);

                if (video.FrameRateNum > 0 && video.FrameRateDen > 0)
                    framerate = (int)Math.Round(video.FrameRateNum / (double)video.FrameRateDen);

                if (track.Bitrate > 0)
                    trackBitrateKbps = (int)(track.Bitrate / 1000);

                videoCodec = FourccToFriendlyName(track.Codec) ?? videoCodec;
                break;
            }

            // Soft-present size is a fallback (WSL may cap width); prefer track geometry.
            if (resolutionTrusted && resolution is null)
            {
                var frame = vlc.FrameSink?.LastFrameSize;
                if (frame is { Width: > 0, Height: > 0 })
                    resolution = frame;
            }

            // Overlay and health metrics publish only after the shared 1s settle.
            if (resolutionTrusted && resolution is { Width: > 0, Height: > 0 } raw)
            {
                var published = _pictureSizeSettler.Observe(raw.Width, raw.Height);
                resolution = published;
                NoteSettledPictureSize(published);
                // A mid-play size change needs the tick to settle once the picture tick stopped.
                if (_pictureSizeSettler.NeedsTick && _pictureTickTimer is null)
                    StartPictureTick();
            }

            // LibVLC media stats report demux/input rates in bytes/s.
            int? demuxKbps = null;
            try
            {
                var stats = media.Statistics;
                var bytesPerSec = stats.DemuxBitrate > 0 ? stats.DemuxBitrate : stats.InputBitrate;
                if (bytesPerSec > 0)
                    demuxKbps = (int)Math.Round(bytesPerSec * 8.0 / 1000.0);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[LinuxVideoPlayerService] Media.Statistics unavailable");
            }

            var bitrateKbps = MeasuredBitrate.ResolveKbps(
                trackBitrateKbps,
                amsBitsPerSecond: 0,
                demuxKbps);

            return new PlaybackMetrics
            {
                Resolution = resolution,
                Framerate = framerate,
                VideoCodec = videoCodec ?? "H.264",
                AudioCodec = null,
                BitrateKbps = bitrateKbps,
                IsBuffering = _isBuffering
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[LinuxVideoPlayerService] Error getting playback metrics");
            return null;
        }
    }

    private static string? FourccToFriendlyName(uint fourcc)
    {
        if (fourcc == 0)
            return null;

        Span<char> chars = stackalloc char[4];
        chars[0] = (char)(fourcc & 0xff);
        chars[1] = (char)((fourcc >> 8) & 0xff);
        chars[2] = (char)((fourcc >> 16) & 0xff);
        chars[3] = (char)((fourcc >> 24) & 0xff);
        var tag = new string(chars).Trim('\0', ' ').ToLowerInvariant();
        return tag switch
        {
            "h264" or "avc1" or "x264" => "H.264",
            "h265" or "hev1" or "hevc" => "H.265",
            "vp09" or "vp9" => "VP9",
            "av01" => "AV1",
            _ => string.IsNullOrWhiteSpace(tag) ? null : tag.ToUpperInvariant()
        };
    }

    private void StartMetricsLoop()
    {
        StopMetricsLoop();
        _metricsTimer = new Timer(_ =>
        {
            try
            {
                var metrics = GetCurrentMetrics();
                if (metrics != null)
                {
                    _ = _healthReporter.ReportPlaybackMetricsAsync(
                        CurrentHealthReportUrl(),
                        _refererUrl,
                        CurrentHealthStreamName(),
                        metrics: metrics);
                }

                _engine.Raise(MediaEngineEvent.Metrics(
                    _session.Snapshot.AttachGeneration,
                    metrics?.BitrateKbps,
                    _isBuffering));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[LinuxVideoPlayerService] Metrics raise failed");
            }
        }, null, PlaybackPolicy.HealthMetricsInterval, PlaybackPolicy.HealthMetricsInterval);
    }

    private void StartStallTick()
    {
        StopStallTick();
        _stallTickTimer = new Timer(_ =>
        {
            // The session and its effects run on the UI thread, like its other callers.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (_stallTickTimer is not null)
                        _engine.Raise(MediaEngineEvent.StallCheck(_session.Snapshot.AttachGeneration));
                }
                catch (Exception ex) { _logger.LogDebug(ex, "[LinuxVideoPlayerService] Stall tick failed"); }
            });
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void StopStallTick()
    {
        _stallTickTimer?.Dispose();
        _stallTickTimer = null;
    }

    private void StartPictureTick()
    {
        StopPictureTick();
        _pictureTickTimer = new Timer(_ =>
        {
            try
            {
                NoteSettledPictureSize(_pictureSizeSettler.Tick());
                ProbeVideo();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[LinuxVideoPlayerService] Picture tick failed");
            }
        }, null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    private void NoteSettledPictureSize((int Width, int Height)? published)
    {
        if (published is not { Height: > 0 } size)
            return;
        _switchBack?.NoteBackupHeight(size.Height);
        // A mid-play size change replaces the stream's stored height too.
        MeasuredPictureSize.Remember(_switching.GetCurrentStream()?.Health, size);
    }

    private void StopPictureTick()
    {
        _pictureTickTimer?.Dispose();
        _pictureTickTimer = null;
    }

    /// <summary>
    /// Tells the session whether this attach has shown video. Called on Ready
    /// and on every picture tick until confirmed; the session fails the stream
    /// with "No video (audio only)" after <see cref="PlaybackPolicy.NoVideoTimeout"/>.
    /// A first-frame size confirms the picture immediately; the overlay still
    /// waits for <see cref="DecodedPictureSizeSettler"/> to settle.
    /// </summary>
    private void ProbeVideo()
    {
        try
        {
            if (_session.Snapshot.IsVideoConfirmed)
            {
                if (!_pictureSizeSettler.NeedsTick)
                    StopPictureTick();
                return;
            }

            var hasVideo = TryGetRawTrustedPictureSize() is { Height: > 0 };
            _engine.Raise(MediaEngineEvent.VideoProbe(_session.Snapshot.AttachGeneration, hasVideo));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxVideoPlayerService] ProbeVideo failed");
        }
    }

    private (int Width, int Height)? TryGetRawTrustedPictureSize()
    {
        if (!IsPlayerResolutionTrusted())
            return null;

        var vlc = _current;
        if (vlc is not { Abandoned: false })
            return null;

        var media = vlc.Player.Media ?? _currentMedia;
        if (media != null)
        {
            foreach (var track in media.Tracks)
            {
                if (track.TrackType != TrackType.Video)
                    continue;
                var video = track.Data.Video;
                if (video.Width > 0 && video.Height > 0)
                    return ((int)video.Width, (int)video.Height);
            }
        }

        var frame = vlc.FrameSink?.LastFrameSize;
        if (frame is { Width: > 0, Height: > 0 })
            return frame;

        return null;
    }

    private void StopMetricsLoop()
    {
        _metricsTimer?.Dispose();
        _metricsTimer = null;
    }

    /// <summary>
    /// App shutdown. Teardown runs as a bounded worker op like everything
    /// else; an abandoned (wedged) pair is skipped entirely — the process is
    /// exiting and a hung dispose would stall shutdown.
    /// </summary>
    public void Dispose()
    {
        _logger.LogInformation("[LinuxVideoPlayerService] Disposing");
        _disposed = true;
        _lifetimeCts.TryCancelSafe();
        _indexSubscription.Dispose();
        StopStallTick();
        StopMetricsLoop();
        _hlsProxy?.Dispose();

        var vlc = _current;
        _current = null;
        if (vlc is { Abandoned: false })
        {
            var disposeTask = RunVlcOpAsync(vlc, "dispose", DisposeTimeout, () =>
            {
                vlc.Player.Playing -= OnPlaying;
                vlc.Player.Buffering -= OnBuffering;
                vlc.Player.EncounteredError -= OnEncounteredError;
                vlc.Player.EndReached -= OnEndReached;
                vlc.Player.Stop();
                vlc.FrameSink?.Dispose();
                vlc.FrameSink = null;
                vlc.Player.Dispose();

                _currentMedia?.Dispose();
                _currentMedia = null;

                DetachLibVlcDiagnostics(vlc);
                vlc.LibVlc.Dispose();
            });

            try
            {
                // Bounded by DisposeTimeout inside RunVlcOpAsync; a wedged
                // dispose is abandoned there rather than stalling shutdown.
                disposeTask.Wait(DisposeTimeout + TimeSpan.FromSeconds(1));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[LinuxVideoPlayerService] Error during disposal");
            }
        }

        PlaybackVisibilityChanged?.Invoke(this, false);
        GC.SuppressFinalize(this);
    }

    private void AttachLibVlcDiagnostics(VlcSession vlc)
    {
        if (vlc.LogHandler != null)
        {
            return;
        }

        vlc.LogHandler = (_, logEventArgs) =>
        {
            try
            {
                var message = logEventArgs.Message?.Trim();
                if (string.IsNullOrWhiteSpace(message))
                {
                    return;
                }

                var module = logEventArgs.Module?.Trim();
                var level = logEventArgs.Level.ToString();
                var renderedMessage = string.IsNullOrWhiteSpace(module)
                    ? $"[LibVLC:{level}] {message}"
                    : $"[LibVLC:{level}:{module}] {message}";

                if (IsLibVlcErrorLevel(level))
                {
                    _logger.LogError("[LinuxVideoPlayerService] {Message}", renderedMessage);
                    if (LibVlcPlaybackFailure.IsFatalAdaptiveDemux(module, message))
                    {
                        RaisePlaybackFailureOnce("LibVLC adaptive demux failed (segment not playable)");
                    }
                    else if (LibVlcPlaybackFailure.IsHttpForbidden(module, message))
                    {
                        RaisePlaybackFailureOnce("LibVLC HTTP 403 (CDN rejected request headers)");
                    }

                    return;
                }

                if (IsLibVlcWarningLevel(level))
                {
                    _logger.LogWarning("[LinuxVideoPlayerService] {Message}", renderedMessage);
                    return;
                }

                if (IsRenderDiagnosticInteresting(message))
                {
                    _logger.LogInformation("[LinuxVideoPlayerService] {Message}", renderedMessage);
                }
            }
            catch
            {
            }
        };

        vlc.LibVlc.Log += vlc.LogHandler;
        _logger.LogInformation("[LinuxVideoPlayerService] LibVLC native diagnostics enabled");
    }

    private static void DetachLibVlcDiagnostics(VlcSession vlc)
    {
        if (vlc.LogHandler == null)
        {
            return;
        }

        try
        {
            vlc.LibVlc.Log -= vlc.LogHandler;
        }
        catch
        {
        }

        vlc.LogHandler = null;
    }

    private static bool IsLibVlcErrorLevel(string level)
    {
        return level.Contains("error", StringComparison.OrdinalIgnoreCase) ||
               level.Contains("crit", StringComparison.OrdinalIgnoreCase) ||
               level.Contains("alert", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLibVlcWarningLevel(string level)
    {
        return level.Contains("warn", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRenderDiagnosticInteresting(string message)
    {
        return message.Contains("egl", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("mesa", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("zink", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("vout", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("aout", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("pulse", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("alsa", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("audio", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("decoder", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("avcodec", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("drm", StringComparison.OrdinalIgnoreCase);
    }

    private void RaisePlaybackFailureOnce(string reason)
    {
        var generation = _session.Snapshot.AttachGeneration;
        if (Interlocked.Exchange(ref _demuxFailureGeneration, generation) == generation)
        {
            return;
        }

        _logger.LogWarning("[LinuxVideoPlayerService] Treating LibVLC failure as stream error: {Reason}", reason);
        _engine.Raise(MediaEngineEvent.Error(generation, reason));
    }
}
