#if ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Hls;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.Common;
using AndroidX.Media3.UI;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using Microsoft.Extensions.Logging;
using System.Threading;

namespace VardyParty.Platforms.Android
{
    [Activity(
        Label = "Video Player",
        Theme = "@style/Maui.MainTheme.NoActionBar",
        MainLauncher = false,
        ScreenOrientation = global::Android.Content.PM.ScreenOrientation.Landscape,
        // A TV can change uiMode (night/day), locale, layout direction, font scale, density or attach a
        // keyboard/remote while the player is up. Without these flags Android destroys and recreates the
        // activity, and OnDestroy would report the player closed. Handle them in place instead.
        ConfigurationChanges = global::Android.Content.PM.ConfigChanges.ScreenSize | global::Android.Content.PM.ConfigChanges.SmallestScreenSize | global::Android.Content.PM.ConfigChanges.ScreenLayout
            | global::Android.Content.PM.ConfigChanges.Orientation | global::Android.Content.PM.ConfigChanges.Density | global::Android.Content.PM.ConfigChanges.UiMode | global::Android.Content.PM.ConfigChanges.Locale
            | global::Android.Content.PM.ConfigChanges.LayoutDirection | global::Android.Content.PM.ConfigChanges.FontScale | global::Android.Content.PM.ConfigChanges.Keyboard
            | global::Android.Content.PM.ConfigChanges.KeyboardHidden | global::Android.Content.PM.ConfigChanges.Navigation)]
    public partial class NativeVideoActivity : Activity
    {
        // Constructor DI - OS will call default ctor which chains to parameterized ctor
        public NativeVideoActivity() : this(ResolveSwitching(), ResolveLogger()) { }

        public NativeVideoActivity(IStreamSwitchingService? switching, ILogger<NativeVideoActivity>? logger, IStreamHealthReporter? healthReporter = null)
        {
            _switching = switching;
            _logger = logger;
            _healthReporter = healthReporter ?? ResolveHealthReporter();
            // Reads _logger when it fires, so a logger injected later (InjectServices) is the one used.
            _engine = PlaybackDiagnostics.CreateEngine(
                VardyParty.AppServiceProvider.ServiceProvider,
                ex => _logger?.LogWarning(ex, "Playback diagnostics observer failed; the [PlayDiag] log may have stopped"),
                () => _logger?.LogWarning("Playback diagnostics sampler is not available; no [PlayDiag] lines will be written"));
            _engine.EngineEvent += (_, engineEvent) => DispatchEngine(engineEvent);
            _engine.AttachHandler = (url, requestHeaders, _) =>
            {
                if (requestHeaders is { Count: > 0 })
                {
                    _requestHeaders = requestHeaders;
                    foreach (var pair in requestHeaders)
                    {
                        if (pair.Key.Equals("referer", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(pair.Value))
                        {
                            _refererUrl = pair.Value;
                            break;
                        }
                    }
                }

                AttachEngine(url);
                return Task.CompletedTask;
            };
            _engine.StopHandler = _ =>
            {
                StopAndReleasePlayer(release: false);
                return Task.CompletedTask;
            };
            EnsurePool();
        }

        // Support post-construction injection for true constructor-like DI via activity factory / lifecycle hook
        public void InjectServices(
            IStreamSwitchingService? switching,
            ILogger<NativeVideoActivity>? logger,
            IStreamHealthReporter? healthReporter = null,
            IEnrichedGameService? enrichedGames = null,
            ResolveFreshPlaybackUrlAsync? resolveFresh = null,
            IStreamResolutionOrchestrator? orchestrator = null)
        {
            if (switching != null) _switching = switching;
            if (logger != null) _logger = logger;
            if (healthReporter != null) _healthReporter = healthReporter;
            if (enrichedGames != null) _enrichedGames = enrichedGames;
            if (resolveFresh != null) _resolveFresh = resolveFresh;
            if (orchestrator != null) _orchestrator = orchestrator;
            _chrome = null; // recreate with latest orchestrator/switching on next EnsureChrome
            EnsurePool();
        }

        private PlaybackChromePresenter EnsureChrome()
        {
            if (_chrome != null) return _chrome;

            _chrome = new PlaybackChromePresenter(
                toastBlock: VpnToastPolicy,
                reportBadStream: async (reason, _) =>
                {
                    if (_orchestrator is null)
                        throw new InvalidOperationException("Report unavailable");
                    await _orchestrator.ReportCurrentStreamAsBadAsync(reason);
                },
                requestNext: () =>
                {
                    _pool?.NotifyViewerNavigation(next: true);
                    return AndroidVideoPlayerService.RequestNextStream();
                },
                cleanupPool: () => _switching?.Cleanup());
            _chrome.StateChanged += (_, __) => RunOnUiThread(ApplyChromeState);
            _chrome.StreamToastDismissed += (_, __) => RunOnUiThread(() =>
            {
                if (_streamToastView != null)
                    _streamToastView.Visibility = global::Android.Views.ViewStates.Gone;
            });
            return _chrome;
        }

        private void ApplyChromeState()
        {
            if (_chrome is null) return;

            var wantMenu = _chrome.IsMenuVisible;
            var wantInfo = _chrome.IsVideoInfoVisible;

            if (_menuPanel != null)
            {
                _menuPanel.Visibility = wantMenu
                    ? global::Android.Views.ViewStates.Visible
                    : global::Android.Views.ViewStates.Gone;
            }

            if (_reportReasonsPanel != null)
            {
                var show = _chrome.IsReportReasonListVisible;
                var appearing = show && _reportReasonsPanel.Visibility != global::Android.Views.ViewStates.Visible;
                var leaving = !show && wantMenu && _reportReasonsPanel.HasFocus;
                _reportReasonsPanel.Visibility = show
                    ? global::Android.Views.ViewStates.Visible
                    : global::Android.Views.ViewStates.Gone;
                // A remote lands on the first reason, and back on "Report stream" when they close.
                if (appearing) _reportReasonsPanel.GetChildAt(0)?.RequestFocus();
                if (leaving) _reportButton?.RequestFocus();
            }

            if (wantMenu && !_isMenuVisible)
                _videoInfoButton?.Post(() => _videoInfoButton.RequestFocus());

            if (wantInfo && !_isInfoVisible)
            {
                try
                {
                    RemoveCallback(_streamToastHandler, _streamToastRunnable);
                    if (_streamToastView != null)
                        _streamToastView.Visibility = global::Android.Views.ViewStates.Gone;
                }
                catch (Exception ex) { LogIgnored("DismissStreamToast", ex); }
                ShowOverlayAnimated();
                StartVideoInfoRefreshLoop();
            }
            else if (!wantInfo && _isInfoVisible)
            {
                StopVideoInfoRefreshLoop();
                HideOverlayAnimated();
            }
            else if (wantInfo)
            {
                StartVideoInfoRefreshLoop();
            }

            _isMenuVisible = wantMenu;
            _isInfoVisible = wantInfo;
            _overlayLocked = _chrome.OverlayLocked;

            if (_reportStatusView != null)
            {
                if (_chrome.ReportState == PlaybackReportUiState.Idle)
                {
                    _reportStatusView.Visibility = global::Android.Views.ViewStates.Gone;
                }
                else
                {
                    _reportStatusView.Text = _chrome.ReportStatusText;
                    _reportStatusView.Visibility = global::Android.Views.ViewStates.Visible;
                }
            }

            if (_streamToastView != null && !_chrome.IsStreamToastVisible)
                _streamToastView.Visibility = global::Android.Views.ViewStates.Gone;

            SyncScoresTickerFromChrome();
            UpdateBackdropVisibility();
        }

        private void LogIgnored(string operation, Exception ex)
            => _logger?.LogDebug(ex, "[NativeVideoActivity] {Operation} failed", operation);

        // Test helpers / query methods to allow unit testing decision logic without running Android UI
        public void SetPreparingForTests(bool preparing) => _isPreparing = preparing;
        public void SetCurrentPlaybackUrlForTests(string? url) => _m3u8Url = url ?? string.Empty;
        public bool CanSwitchTo(string candidateUrl)
            => PlaybackPolicy.CanAttach(_m3u8Url, candidateUrl, _isPreparing);

        private static IStreamSwitchingService? ResolveSwitching()
        {
            try
            {
                return VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(IStreamSwitchingService)) as IStreamSwitchingService;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NativeVideoActivity] ResolveSwitching failed: {ex.Message}");
                return null;
            }
        }

        private static ILogger<NativeVideoActivity>? ResolveLogger()
        {
            try
            {
                var lf = VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(ILoggerFactory)) as ILoggerFactory;
                return lf?.CreateLogger<NativeVideoActivity>();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NativeVideoActivity] ResolveLogger failed: {ex.Message}");
                return null;
            }
        }

        private static IStreamHealthReporter? ResolveHealthReporter()
        {
            try
            {
                return VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(IStreamHealthReporter)) as IStreamHealthReporter;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NativeVideoActivity] ResolveHealthReporter failed: {ex.Message}");
                return null;
            }
        }

        private IExoPlayer? _player;
        private InternalPlayerListener? _playerListener;
        private PlayerView? _playerView;
        /// <summary>Live HLS fell behind the window — recover by seeking to live edge (capped per attach).</summary>
        private int _behindLiveWindowRecoveries;
        private long _behindLiveWindowRecoveryGeneration;
        private TextView? _titleView;
        private TextView? _statusView;
        private TextView? _indexView;
        private TextView? _identitySuffixView;
        private LinearLayout? _identityRow;
        private TextView? _sourceBadgeView;
        private TextView? _qualityView;
        private TextView? _resBrView;
        private global::Android.Views.View? _overlayContainer;
        private global::Android.Widget.ProgressBar? _bufferingIndicator;
        private global::Android.OS.Handler? _overlayHandler;
        private Java.Lang.IRunnable? _overlayHideRunnable;
        private const int OverlayTimeoutMs = 3000;
        private bool _overlayLocked;
        private bool _isBuffering;
        private readonly PlaybackStatusTracker _statusTracker = new();
        private bool _playerFaulted;
        private global::Android.OS.Handler? _statusHandler;
        private Java.Lang.Runnable? _statusRunnable;
        private string? _gameTitle;
        private bool _suppressOverlayShow;
        /// <summary>Next/Prev/chip in flight — video-info hides size/bitrate/URLs until attach settles.</summary>
        private bool _streamSwitchInProgress;
        private int? _videoWidth;
        private readonly PlaybackTransferMeter _transferMeter = new();
        private bool _anticipatingToken;
        private int? _videoHeight;
        private readonly DecodedPictureSizeSettler _pictureSizeSettler = new();
        private global::Android.OS.Handler? _pictureSizeSettleHandler;
        private Java.Lang.IRunnable? _pictureSizeSettleRunnable;
        private string _m3u8Url = string.Empty;
        private string? _refererUrl;
        private IReadOnlyDictionary<string, string>? _requestHeaders;
        private IStreamSwitchingService? _switching;
        private ILogger<NativeVideoActivity>? _logger;
        private IStreamHealthReporter? _healthReporter;
        private IEnrichedGameService? _enrichedGames;
        private ResolveFreshPlaybackUrlAsync? _resolveFresh;
        private IStreamResolutionOrchestrator? _orchestrator;
        private Timer? _healthReportTimer;
        private bool _isPreparing;
        private IDisposable? _healthySub;
        private IDisposable? _indexSub;
        private IDisposable? _gamesSub;
        private VardyParty.Ports.IGeoLocationProbe? _geoProbe;
        private Action? _geoProbeUpdatedHandler;
        private VardyParty.Ports.IVpnExitDescriber? _vpnExitDescriber;
        private Action? _vpnExitUpdatedHandler;
        private readonly object _gamesLock = new();
        private Dictionary<string, List<Game>>? _latestGamesByLeague;
        private string _currentLeague = string.Empty;
        private string _currentHomeTeam = string.Empty;
        private string _currentAwayTeam = string.Empty;
        private string _playbackStateText = VardyParty.Resources.Strings.Resources.StatusPlaying;
        private VardyParty.Kernel.PlayerOverlayInfo? _lastOverlayInfo;
        private global::Android.Widget.ImageButton? _menuButton;
        private LinearLayout? _menuPanel;
        private global::Android.Views.View? _menuBackdrop;
        private TextView? _reportStatusView;
        private global::Android.Widget.Button? _reportButton;
        private LinearLayout? _reportReasonsPanel;
        private global::Android.Widget.Button? _videoInfoButton;
        private FrameLayout? _scoresTickerContainer;
        private LinearLayout? _tickerTrack;
        private TextView? _tickerText1;
        private TextView? _tickerText2;
        private global::Android.Views.View? _tickerGap;
        private global::Android.OS.Handler? _tickerHandler;
        private Java.Lang.Runnable? _tickerRunnable;
        private float _tickerScrollX;
        private int _tickerCopyWidth;
        private int _tickerGapPx;
        private float _tickerPixelsPerFrame = 2f; // scroll speed
        /// <summary>Uptime millis when auto-scroll may begin (hold so the head is readable).</summary>
        private long _tickerScrollHoldUntilMs;
        private const long TickerScrollStartDelayMs = 5000;
        private bool _isScoresTickerVisible;
        private ScoresTickerMode _scoresTickerMode = ScoresTickerMode.SameLeagueInPlay;
        private PlaybackChromePresenter? _chrome;
        private bool _isMenuVisible;
        private bool _isInfoVisible;
        private bool _isTvDevice;
        private TextView? _streamToastView;
        private global::Android.OS.Handler? _streamToastHandler;
        private Java.Lang.IRunnable? _streamToastRunnable;
        private global::Android.OS.Handler? _videoInfoRefreshHandler;
        private Java.Lang.IRunnable? _videoInfoRefreshRunnable;
        private int _lastToastIndex = -1;
        private int _lastToastTotal = -1;
        private bool _playbackResultReported;
        private const int PlayerStateIdle = 1;
        private const int PlayerStateBuffering = 2;
        private const int PlayerStateReady = 3;
        private const int PlayerStateEnded = 4;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            // This Activity's window is not the MAUI homepage. Keep-screen-on
            // must be set here or the phone dims mid-watch.
            VardyParty.AndroidScreenAwake.HoldPlayerWindow(Window);

            // Hide system UI (status bar and navigation bar) for full-screen video experience
            HideSystemUI();

            // Allow activity factory to inject services for constructor-like DI
            try { AndroidActivityFactory.Inject(this); }
            catch (Exception ex) { LogIgnored("AndroidActivityFactory.Inject", ex); }

            _isTvDevice = MauiProgram.IsTv;

            // Services are injected by AndroidActivityFactory during activity creation; no fallback here.

            _m3u8Url = Intent?.GetStringExtra("M3U8_URL") ?? string.Empty;
            // Game title (prefer BBC display names) passed from caller route
            _gameTitle = Intent?.GetStringExtra("TITLE") ?? string.Empty;
            _refererUrl = Intent?.GetStringExtra("REFERER_URL") ?? string.Empty;
            _requestHeaders = AndroidVideoPlayerService.CurrentRequestHeaders;
            _currentLeague = Intent?.GetStringExtra("LEAGUE") ?? string.Empty;
            _currentHomeTeam = Intent?.GetStringExtra("HOME_TEAM") ?? string.Empty;
            _currentAwayTeam = Intent?.GetStringExtra("AWAY_TEAM") ?? string.Empty;

            // Basic UI: PlayerView with overlay.
            // LoadControl sizes the download window around the playhead. Live backoff
            // (sitting ~DesiredLiveOffsetSeconds behind the edge) is set per MediaItem
            // in AttachEngine — without that, BufferedPercentage sits near 0% on live HLS.
            var loadControl = new DefaultLoadControl.Builder()
                .SetBufferDurationsMs(
                    PlaybackPolicy.AndroidMinBufferMs,
                    PlaybackPolicy.AndroidMaxBufferMs,
                    PlaybackPolicy.AndroidBufferForPlaybackMs,
                    PlaybackPolicy.AndroidBufferForPlaybackAfterRebufferMs)!
                .Build()!;
            _player = new ExoPlayerBuilder(this)
                .SetLoadControl(loadControl)!
                .Build()!;
            PlaybackRecoverySignals.PlayingTokenReady += OnPlayingTokenReady;
            _playerView = new PlayerView(this) { Player = _player };
            _playerListener = new InternalPlayerListener(this);
            // disable built-in controller (remove play/prev/next/seek UI)
            try { _playerView.UseController = false; } catch { }

            // Wrap PlayerView in a container for proper pinch-to-zoom
            var playerContainer = new FrameLayout(this);
            playerContainer.AddView(_playerView);

            // Enable pinch-to-zoom for phone users (Lubo!)
            SetupPinchZoom(playerContainer, _playerView);

            var root = new FrameLayout(this);
            root.SetBackgroundColor(global::Android.Graphics.Color.Black);
            root.AddView(playerContainer);

            // Overlay panel with separate styled lines for better readability and localization
            // Scale UI values using device density to improve readability across devices
            var resources = Resources ?? throw new InvalidOperationException("Resources are unavailable.");
            var metrics = resources.DisplayMetrics ?? throw new InvalidOperationException("Display metrics are unavailable.");
            float density = metrics.Density; // dp scaling
            float scaledDensity = density * (resources.Configuration?.FontScale ?? 1f); // sp scaling for fonts

            // Use conservative base sizes and avoid upscaling on TV so overlay fits
            float fontScaleCap = Math.Min(1.0f, scaledDensity); // do not upscale
            float titleSp = 16f * fontScaleCap;
            float bodySp = 12f * fontScaleCap;
            float smallSp = 10f * fontScaleCap;

            int paddingDp = (int)(8 * density);
            int outerRightDp = (int)(20 * density);
            int outerTopDp = (int)(20 * density);

            // Title will show the game (Home vs Away) at top
            _titleView = new TextView(this) { Text = string.Empty };
            _titleView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, titleSp);
            _titleView.SetTypeface(global::Android.Graphics.Typeface.DefaultBold, global::Android.Graphics.TypefaceStyle.Bold);
            _titleView.SetTextColor(global::Android.Graphics.Color.White);
            ConfigureEmojiFriendlyTextView(_titleView);

            // Reduced body fonts for tighter layout
            _statusView = new TextView(this);
            // Use consistent body font for status/index/quality lines
            _statusView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
            _statusView.SetTextColor(global::Android.Graphics.Color.White);

            _indexView = new TextView(this);
            _indexView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
            _indexView.SetTextColor(global::Android.Graphics.Color.White);
            _indexView.SetMaxLines(1);
            _indexView.SetSingleLine(true);

            _sourceBadgeView = new TextView(this)
            {
                Visibility = global::Android.Views.ViewStates.Gone
            };
            _sourceBadgeView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, smallSp);
            _sourceBadgeView.SetTypeface(global::Android.Graphics.Typeface.DefaultBold, global::Android.Graphics.TypefaceStyle.Bold);
            _sourceBadgeView.SetPadding((int)(6 * density), (int)(1 * density), (int)(6 * density), (int)(1 * density));

            _identitySuffixView = new TextView(this);
            _identitySuffixView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
            _identitySuffixView.SetTextColor(global::Android.Graphics.Color.White);
            _identitySuffixView.SetMaxLines(1);
            _identitySuffixView.SetSingleLine(true);
            _identitySuffixView.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;

            _qualityView = new TextView(this);
            _qualityView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
            _qualityView.SetTextColor(global::Android.Graphics.Color.White);

            _resBrView = new TextView(this);
            // Stream detail (aspect/buffer/codecs/urls) should use a smaller font
            _resBrView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, smallSp);
            _resBrView.SetTextColor(global::Android.Graphics.Color.LightGray);
            _resBrView.SetMaxLines(8);
            _resBrView.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;

            var linear = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical
            };
            // store overlay container to control visibility/animations
            _overlayContainer = linear;
            linear.Background = new global::Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.ParseColor("#99000000"));
            linear.AddView(_titleView);
            linear.AddView(_statusView);

            _identityRow = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal
            };
            _identityRow.SetGravity(global::Android.Views.GravityFlags.CenterVertical);
            var indexParams = new LinearLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = global::Android.Views.GravityFlags.CenterVertical,
                RightMargin = (int)(6 * density)
            };
            var badgeParams = new LinearLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = global::Android.Views.GravityFlags.CenterVertical,
                RightMargin = (int)(6 * density)
            };
            var suffixParams = new LinearLayout.LayoutParams(
                0,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent, 1f)
            {
                Gravity = global::Android.Views.GravityFlags.CenterVertical
            };
            _identityRow.AddView(_indexView, indexParams);
            _identityRow.AddView(_sourceBadgeView, badgeParams);
            _identityRow.AddView(_identitySuffixView, suffixParams);
            linear.AddView(_identityRow);
            linear.AddView(_qualityView);
            linear.AddView(_resBrView);
            linear.Alpha = 0.95f;
            linear.SetPadding(paddingDp, paddingDp, paddingDp, paddingDp);

            // Cap overlay at half the screen width so long source URLs don't push it across the screen.
            int overlayMaxWidth = metrics.WidthPixels / 2;
            var overlayParams = new FrameLayout.LayoutParams(overlayMaxWidth, global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                // Top-right keeps broadcaster score bugs (usually top-left) visible on TV feeds.
                Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Right,
                RightMargin = outerRightDp,
                TopMargin = outerTopDp
            };
            root.AddView(linear, overlayParams);

            // Stream toast — top-right, just below the detail overlay.
            // Shows "1/2 · V1 · Fubo US · 720p" briefly when a new stream starts and the info overlay is hidden.
            _streamToastView = new TextView(this)
            {
                Visibility = global::Android.Views.ViewStates.Gone
            };
            _streamToastView.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
            _streamToastView.SetTextColor(global::Android.Graphics.Color.White);
            _streamToastView.SetTypeface(global::Android.Graphics.Typeface.DefaultBold, global::Android.Graphics.TypefaceStyle.Bold);
            _streamToastView.Background = new global::Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.ParseColor("#99000000"));
            _streamToastView.SetPadding(paddingDp, (int)(4 * density), paddingDp, (int)(4 * density));
            var streamToastParams = new FrameLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Right,
                RightMargin = outerRightDp,
                TopMargin = outerTopDp + (int)(80 * density)
            };
            root.AddView(_streamToastView, streamToastParams);
            _streamToastHandler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            _streamToastRunnable = new Java.Lang.Runnable(() =>
            {
                try
                {
                    _chrome?.DismissStreamToast();
                    if (_streamToastView != null)
                        _streamToastView.Visibility = global::Android.Views.ViewStates.Gone;
                }
                catch { }
            });

            _bufferingIndicator = new global::Android.Widget.ProgressBar(
                this,
                null,
                global::Android.Resource.Attribute.ProgressBarStyleLarge)
            {
                Indeterminate = true,
                Visibility = global::Android.Views.ViewStates.Gone
            };
            try
            {
                _bufferingIndicator.IndeterminateTintList =
                    global::Android.Content.Res.ColorStateList.ValueOf(global::Android.Graphics.Color.White);
            }
            catch (Exception ex) { LogIgnored("BufferingIndicatorTint", ex); }

            int spinnerDp = _isTvDevice ? 72 : 48;
            int spinnerPx = (int)(spinnerDp * density);
            var bufferingParams = new FrameLayout.LayoutParams(spinnerPx, spinnerPx)
            {
                Gravity = global::Android.Views.GravityFlags.Center
            };
            root.AddView(_bufferingIndicator, bufferingParams);

            // Setup overlay hide handler and runnable
            _overlayHandler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            _overlayHideRunnable = new Java.Lang.Runnable(() => HideOverlayAnimated());

            _menuBackdrop = new global::Android.Views.View(this)
            {
                Visibility = global::Android.Views.ViewStates.Gone,
                Clickable = true
            };
            _menuBackdrop.SetBackgroundColor(global::Android.Graphics.Color.Transparent);
            _menuBackdrop.Click += (_, __) =>
            {
                HideMenu();
                HideInfoOverlay();
            };
            root.AddView(_menuBackdrop, new FrameLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.MatchParent,
                global::Android.Views.ViewGroup.LayoutParams.MatchParent));

            _menuPanel = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Visibility = global::Android.Views.ViewStates.Gone,
                Clickable = true,
                Focusable = true
            };
            _menuPanel.Background = new global::Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.ParseColor("#CC101010"));
            _menuPanel.SetPadding((int)(12 * density), (int)(12 * density), (int)(12 * density), (int)(12 * density));

            var reportButton = new global::Android.Widget.Button(this) { Text = "Report stream" };
            _reportButton = reportButton;
            var videoInfoButton = new global::Android.Widget.Button(this) { Text = "Video Info" };
            _videoInfoButton = videoInfoButton;
            var inPlayScoresButton = new global::Android.Widget.Button(this) { Text = "Scores" };

            _reportStatusView = new TextView(this)
            {
                Text = "Reporting stream...",
                Visibility = global::Android.Views.ViewStates.Gone
            };
            _reportStatusView.SetTextColor(global::Android.Graphics.Color.ParseColor("#FFB300"));

            void ApplyTvMenuFocusStyling(global::Android.Widget.Button button)
            {
                if (!_isTvDevice) return;

                button.Focusable = true;
                button.FocusableInTouchMode = true;
                button.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#202020"));
                button.SetTextColor(global::Android.Graphics.Color.White);
                button.FocusChange += (_, args) =>
                {
                    if (args.HasFocus)
                    {
                        button.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#4A9EFF"));
                        button.SetTextColor(global::Android.Graphics.Color.Black);
                    }
                    else
                    {
                        button.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#202020"));
                        button.SetTextColor(global::Android.Graphics.Color.White);
                    }
                };
            }

            ApplyTvMenuFocusStyling(videoInfoButton);
            ApplyTvMenuFocusStyling(inPlayScoresButton);
            ApplyTvMenuFocusStyling(reportButton);

            EnsureChrome();

            videoInfoButton.Click += (_, __) => EnsureChrome().ShowVideoInfo();

            inPlayScoresButton.Click += (_, __) => EnsureChrome().ToggleScores();

            reportButton.Click += (_, __) => EnsureChrome().ToggleReportReasons();

            var reasons = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical,
                Visibility = global::Android.Views.ViewStates.Gone
            };
            _reportReasonsPanel = reasons;
            foreach (var reason in StreamReportReason.All)
            {
                var reasonButton = new global::Android.Widget.Button(this) { Text = reason };
                ApplyTvMenuFocusStyling(reasonButton);
                reasonButton.Click += async (_, __) =>
                {
                    var chrome = EnsureChrome();
                    await chrome.ReportBadStreamAsync(reason);
                    try { await Task.Delay(PlaybackChromePresenter.ReportStatusLinger); }
                    catch (Exception ex) { LogIgnored("ReportStatusDelay", ex); }
                    chrome.ClearReportStatus();
                    chrome.HideMenu();
                };
                reasons.AddView(reasonButton);
            }

            _menuPanel.AddView(videoInfoButton);
            _menuPanel.AddView(inPlayScoresButton);
            _menuPanel.AddView(reportButton);
            _menuPanel.AddView(reasons);
            _menuPanel.AddView(_reportStatusView);

            var menuPanelParams = new FrameLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = global::Android.Views.GravityFlags.Bottom | global::Android.Views.GravityFlags.Left,
                LeftMargin = (int)(16 * density),
                BottomMargin = (int)((16 + 44 + 8) * density)
            };
            root.AddView(_menuPanel, menuPanelParams);

            // Seamless infinite ticker (Windows-style): one horizontal track
            // with copy A + gap + copy B, translated as a unit inside a clipped
            // viewport. Dual TranslationX on stacked TextViews still failed on
            // BRAVIA when Measure/Layout lagged RequestLayout — the second
            // copy stayed viewport-capped and never entered from the right.
            // Exact EXACTLY widths + sync Measure/Layout make the track wider
            // than the screen so the trailing copy is real laid-out glyphs.
            _scoresTickerContainer = new FrameLayout(this)
            {
                Visibility = global::Android.Views.ViewStates.Gone
            };
            _scoresTickerContainer.Background = new global::Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.ParseColor("#CC101010"));
            _scoresTickerContainer.SetPadding((int)(12 * density), (int)(8 * density), (int)(12 * density), (int)(8 * density));
            _scoresTickerContainer.SetClipChildren(true);
            _scoresTickerContainer.SetClipToPadding(true);
            _tickerGapPx = (int)(64 * density);

            TextView MakeTickerTextView()
            {
                var tv = new TextView(this) { Text = string.Empty };
                tv.SetTextColor(global::Android.Graphics.Color.White);
                tv.SetTextSize(global::Android.Util.ComplexUnitType.Sp, bodySp);
                ConfigureEmojiFriendlyTextView(tv);
                tv.SetSingleLine(true);
                // Do not SetHorizontallyScrolling — that arms TextView's own
                // marquee engine and interferes with TranslationX (see 9239408).
                tv.Ellipsize = null;
                tv.SetPadding(0, 0, 0, 0);
                return tv;
            }

            _tickerTrack = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal
            };
            _tickerText1 = MakeTickerTextView();
            _tickerText2 = MakeTickerTextView();
            _tickerGap = new global::Android.Views.View(this);
            // Exact widths are applied in ApplyTickerCopyLayout once text is known.
            _tickerTrack.AddView(_tickerText1, new LinearLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent));
            _tickerTrack.AddView(_tickerGap, new LinearLayout.LayoutParams(
                _tickerGapPx,
                1));
            _tickerTrack.AddView(_tickerText2, new LinearLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent));
            _scoresTickerContainer.AddView(_tickerTrack, new FrameLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                global::Android.Views.GravityFlags.CenterVertical | global::Android.Views.GravityFlags.Left));

            // Runnable-based scroll loop: runs every ~16ms (~60fps)
            _tickerHandler = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            _tickerRunnable = new Java.Lang.Runnable(() =>
            {
                if (_tickerTrack == null || _tickerText1 == null || _scoresTickerContainer == null) return;

                if (_tickerCopyWidth <= 0)
                {
                    ApplyTickerCopyLayout();
                }

                if (_tickerCopyWidth <= 0)
                {
                    PostDelayedCallback(_tickerHandler, _tickerRunnable, 32);
                    return;
                }

                var contentWidth = Math.Max(0, _tickerCopyWidth);
                var viewportWidth = Math.Max(_scoresTickerContainer.Width, _scoresTickerContainer.MeasuredWidth)
                    - _scoresTickerContainer.PaddingLeft
                    - _scoresTickerContainer.PaddingRight;

                if (!TickerMarquee.ShouldLoop(contentWidth, viewportWidth))
                {
                    _tickerScrollX = 0f;
                    _tickerTrack.TranslationX = 0f;
                    if (_tickerText2 != null)
                    {
                        _tickerText2.Visibility = global::Android.Views.ViewStates.Gone;
                    }

                    if (_tickerGap != null)
                    {
                        _tickerGap.Visibility = global::Android.Views.ViewStates.Gone;
                    }

                    PostDelayedCallback(_tickerHandler, _tickerRunnable, 16);
                    return;
                }

                if (_tickerText2 != null)
                {
                    _tickerText2.Visibility = global::Android.Views.ViewStates.Visible;
                }

                if (_tickerGap != null)
                {
                    _tickerGap.Visibility = global::Android.Views.ViewStates.Visible;
                }

                // Hold at the start so the reader can see the head before motion.
                var nowMs = global::Android.OS.SystemClock.UptimeMillis();
                if (nowMs < _tickerScrollHoldUntilMs)
                {
                    _tickerScrollX = 0f;
                    _tickerTrack.TranslationX = 0f;
                    PostDelayedCallback(_tickerHandler, _tickerRunnable, 16);
                    return;
                }

                var period = TickerMarquee.LoopPeriod(contentWidth, _tickerGapPx);
                _tickerScrollX = (float)TickerMarquee.WrapPositive(_tickerScrollX + _tickerPixelsPerFrame, period);
                // One transform on the whole track — copy B is laid out to the
                // right of the gap, so it fills the viewport as A exits left.
                _tickerTrack.TranslationX = -_tickerScrollX;

                PostDelayedCallback(_tickerHandler, _tickerRunnable, 16);
            });

            var scoresParams = new FrameLayout.LayoutParams(
                global::Android.Views.ViewGroup.LayoutParams.MatchParent,
                global::Android.Views.ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = global::Android.Views.GravityFlags.Bottom,
                LeftMargin = (int)(16 * density),
                RightMargin = (int)(16 * density),
                BottomMargin = _isTvDevice ? (int)(24 * density) : (int)(72 * density)
            };
            root.AddView(_scoresTickerContainer, scoresParams);

            _scoresTickerContainer.Clickable = true;
            // Clickable alone also makes it focusable: D-pad Down off the menu's last item would
            // land on it, and OK would be swallowed there.
            _scoresTickerContainer.Focusable = false;
            _scoresTickerContainer.Click += (_, __) =>
            {
                if (!_isTvDevice)
                {
                    CycleScoresTickerMode();
                }
            };

            _menuButton = new global::Android.Widget.ImageButton(this)
            {
                Visibility = _isTvDevice ? global::Android.Views.ViewStates.Gone : global::Android.Views.ViewStates.Visible
            };
            _menuButton.SetImageResource(global::Android.Resource.Drawable.IcMenuMore);
            _menuButton.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#AA000000"));
            _menuButton.Click += (_, __) =>
            {
                if (_isMenuVisible) HideMenu();
                else ShowMenu();
            };

            var menuButtonParams = new FrameLayout.LayoutParams((int)(44 * density), (int)(44 * density))
            {
                Gravity = global::Android.Views.GravityFlags.Bottom | global::Android.Views.GravityFlags.Left,
                LeftMargin = (int)(16 * density),
                BottomMargin = (int)(16 * density)
            };
            root.AddView(_menuButton, menuButtonParams);

            SetContentView(root);
            root.KeepScreenOn = true;
            VardyParty.AndroidScreenAwake.HoldPlayerWindow(Window);

            SubscribeToGamesSnapshot();
            SubscribeToStreamSwitching();
            InitializeMatchToast(root, density);
            InitializeVpnReconnectToast(root, density);
            InitializePresenceNotice(root, density);

            if (!string.IsNullOrEmpty(_m3u8Url))
            {
                _logger?.LogInformation("[NativeVideoActivity] Starting initial playback: {Url}", AttachLogMessages.SourceOrUnknown(_m3u8Url));
                AttachViaSession(_m3u8Url, usedCachedUrl: true);
                RefreshPlaybackStatus();
            }

            HideOverlayAnimated();
        }

        private void SubscribeToStreamSwitching()
        {
            try
            {
                if (_switching == null)
                {
                    return;
                }

                _healthySub = _switching.HealthyStreamsUpdated.Subscribe(_ =>
                {
                    try
                    {
                        SyncHealthyStreamCount();
                        RunOnUiThread(() =>
                        {
                            UpdateOverlayFromCurrentStream();
                            ShowStreamToastIfNeeded();
                        });
                    }
                    catch (Exception ex) { LogIgnored("HealthyStreamsUpdated", ex); }
                });

                _indexSub = _switching.CurrentStreamIndexChanged.Subscribe(_ =>
                {
                    try
                    {
                        RunOnUiThread(() =>
                        {
                            UpdateOverlayFromCurrentStream();
                            TrySwitchToCurrentStream();
                            ShowStreamToastIfNeeded();
                        });
                    }
                    catch (Exception ex) { LogIgnored("CurrentStreamIndexChanged", ex); }
                });

                UpdateOverlayFromCurrentStream();
                SyncHealthyStreamCount();

                try
                {
                    _geoProbe = ResolveGeoProbe();
                    _geoProbeUpdatedHandler = () => RunOnUiThread(() => UpdateOverlayFromCurrentStream());
                    _geoProbe?.Updated += _geoProbeUpdatedHandler;
                }
                catch (Exception ex) { LogIgnored("SubscribeGeoProbe", ex); }

                try
                {
                    _vpnExitDescriber = ResolveVpnExitDescriber();
                    _vpnExitUpdatedHandler = () => RunOnUiThread(() => UpdateOverlayFromCurrentStream());
                    _vpnExitDescriber?.Updated += _vpnExitUpdatedHandler;
                    _ = _vpnExitDescriber?.EnsureFreshAsync();
                }
                catch (Exception ex) { LogIgnored("SubscribeVpnExitDescriber", ex); }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] Failed to subscribe to stream switching");
            }
        }

        private int _switchAttachGeneration;
        private CancellationTokenSource? _attachLifetimeCts;

        private void TrySwitchToCurrentStream()
        {
            if (_suppressIndexDrivenSwitch)
                return;

            var current = _switching?.GetCurrentStream();
            if (current is null)
                return;

            // FB soak tokens are one-shot — never hand ExoPlayer the find-phase URL.
            // Row already on screen (e.g. index put back after a failed switch):
            // never re-/play the stream being left.
            if (_session.IsInPlayer(_m3u8Url, current.ResolvedM3U8Url))
            {
                _pool?.SkipTargetHoldingThePicture(current, current.ResolvedM3U8Url!, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                return;
            }

            BeginStreamSwitchOverlayScrub();

            var plan = _pool?.PlanSwitch(current)
                ?? PlaybackUrlReusePolicy.PlanSwitch(current, DateTimeOffset.UtcNow, _switching?.CurrentWantsVpn, _switching?.CurrentExit);
            _logger?.LogInformation(
                "[NativeVideoActivity] Switch plan for {Channel}: {Plan} ({Reason})",
                current.Stream?.Channel ?? "(null)",
                plan.Kind,
                plan.Reason);
            if (plan.Kind == PlaybackSwitchKind.ResolveFresh)
            {
                var gen = Interlocked.Increment(ref _switchAttachGeneration);
                var token = ReplaceAttachLifetimeToken();
                _ = AttachOneShotFreshAsync(current, gen, token);
                return;
            }

            try
            {
                var url = current.ResolvedM3U8Url;
                if (string.IsNullOrWhiteSpace(url))
                {
                    // Index already advanced in the overlay; without a URL the
                    // ExoPlayer keeps the previous stream (often V2), so take the
                    // shared failed-switch path.
                    _logger?.LogWarning(
                        "[NativeVideoActivity] Current stream has no ResolvedM3U8Url - not switched (was showing {Channel})",
                        current.Stream?.Channel ?? "(null)");
                    EndStreamSwitchOverlayScrub();
                    if (_pool is { } pool)
                        pool.SkipFailedSwitchTarget(current, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                    else
                        RevertIndexToPlaying();
                    return;
                }

                if (_session.IsInPlayer(_m3u8Url, url))
                {
                    _pool?.SkipTargetHoldingThePicture(current, url, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                    EndStreamSwitchOverlayScrub();
                    return;
                }

                // Rule 3 (docs "No loops"): same feed as a failed or the playing stream - skip it.
                if (_pool?.DuplicateFeedReason(current, url, _m3u8Url) is { } dupCached)
                {
                    _logger?.LogInformation("[NativeVideoActivity] Skipping {Channel}: {Why}", current.Stream?.Channel ?? "(null)", dupCached);
                    _pool.SkipDuplicateTarget(current, dupCached, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                    EndStreamSwitchOverlayScrub();
                    return;
                }

                ApplySoakHeadersFromStream(current);
                _logger?.LogInformation(
                    "[NativeVideoActivity] Switching player to current stream URL {Url} Referer={Referer}",
                    AttachLogMessages.SourceOrUnknown(url),
                    LogRedaction.RedactUrls(_refererUrl ?? "(none)"));
                AttachViaSession(url, usedCachedUrl: true);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] Failed switching to current stream URL");
                EndStreamSwitchOverlayScrub();
            }
        }

        private async Task AttachOneShotFreshAsync(
            EnrichedStream current,
            int generation,
            CancellationToken cancellationToken)
        {
            // End scrub on every terminal exit that still owns this generation. A newer
            // Begin (generation bump) keeps the flag — do not clear for them.
            var ended = false;
            void EndIfOwned()
            {
                if (ended)
                    return;
                if (generation != Volatile.Read(ref _switchAttachGeneration))
                    return;
                ended = true;
                EndStreamSwitchOverlayScrub();
            }

            try
            {
                if (_resolveFresh is null)
                {
                    _logger?.LogWarning(
                        "[NativeVideoActivity] One-shot stream {Channel} needs fresh /play but resolveFresh is null",
                        current.Stream?.Channel ?? "(null)");
                    EndIfOwned();
                    return;
                }

                _logger?.LogInformation(
                    "[NativeVideoActivity] Re-resolving {Kind} m3u8 for {Channel}",
                    PlaybackUrlReusePolicy.IsV2Row(current) ? "MP chip (/mp)" : "one-shot FB/V1 (/play)",
                    current.Stream?.Channel ?? "(null)");
                // Make-before-break: ExoPlayer keeps playing the current stream while
                // /play (or the warm pre-resolve) runs; only the overlay changes.
                var playingUrl = _m3u8Url;
                var playing = _pool?.FindPlayingRow(playingUrl, current);
                ShowSwitchStatusToast(PlaybackUrlReusePolicy.SwitchPendingText(current.Stream?.Channel));
                string? url;
                try
                {
                    url = await _resolveFresh(current, cancellationToken).ConfigureAwait(false);
                }
                catch (VardyParty.Kernel.InfrastructureUnavailableException ex)
                {
                    // The local service gave no verdict: same as "no URL" below - stay on
                    // the playing row, put the index back. Nothing is reported or removed.
                    _logger?.LogWarning("[NativeVideoActivity] Fresh /play for {Channel} deferred - local service unavailable: {Message}",
                        current.Stream?.Channel ?? "(null)", ex.Message);
                    url = null;
                }
                if (cancellationToken.IsCancellationRequested
                    || generation != Volatile.Read(ref _switchAttachGeneration))
                    return;

                if (string.IsNullOrWhiteSpace(url))
                {
                    // Not a switch: say so, then move on to the next untried row (the user
                    // asked to leave this one); stay on the playing row only when nothing
                    // else is left (PlaybackPoolCommandActions.SkipFailedSwitchTarget).
                    _logger?.LogWarning(
                        "[NativeVideoActivity] Fresh resolve returned no URL for {Channel} - not switched (playing {Playing})",
                        current.Stream?.Channel ?? "(null)",
                        playing?.Stream?.Channel ?? "(null)");
                    EndIfOwned();
                    RunOnUiThread(() =>
                    {
                        if (!ReferenceEquals(_switching?.GetCurrentStream(), current))
                            return;
                        if (_pool is { } pool)
                        {
                            pool.SkipFailedSwitchTarget(current, playingUrl, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                            return;
                        }

                        ShowSwitchStatusToast(PlaybackUrlReusePolicy.SwitchFailedText(current.Stream?.Channel));
                        RevertIndexToPlaying();
                    });
                    return;
                }

                RunOnUiThread(() =>
                {
                    if (cancellationToken.IsCancellationRequested
                        || generation != Volatile.Read(ref _switchAttachGeneration))
                        return;
                    if (!ReferenceEquals(_switching?.GetCurrentStream(), current))
                    {
                        EndIfOwned();
                        return;
                    }

                    if (_session.IsInPlayer(_m3u8Url, url))
                    {
                        _pool?.SkipTargetHoldingThePicture(current, url, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                        EndIfOwned();
                        return;
                    }

                    // Rule 3 (docs "No loops"): the fresh URL is a feed that failed this
                    // cycle, or the one already playing - skip it, inherit its status.
                    if (_pool?.DuplicateFeedReason(current, url, _m3u8Url) is { } dupFresh)
                    {
                        _logger?.LogInformation("[NativeVideoActivity] Skipping {Channel}: {Why}", current.Stream?.Channel ?? "(null)", dupFresh);
                        _pool.SkipDuplicateTarget(current, dupFresh, _m3u8Url, ShowSwitchStatusToast, RunWithIndexSwitchSuppressed);
                        EndIfOwned();
                        return;
                    }

                    ApplySoakHeadersFromStream(current);
                    _logger?.LogInformation(
                        "[NativeVideoActivity] Switching player to fresh one-shot URL {Url} Referer={Referer}",
                        AttachLogMessages.SourceOrUnknown(url),
                        LogRedaction.RedactUrls(_refererUrl ?? "(none)"));
                    // Scrub ends on READY / video confirm / player error / 15s timeout.
                    AttachViaSession(url, usedCachedUrl: false);
                });
            }
            catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                EndIfOwned();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] Fresh one-shot /play failed for {Channel}",
                    current.Stream?.Channel ?? "(null)");
                EndIfOwned();
            }
        }

        private Java.Lang.IRunnable? _streamSwitchScrubTimeout;

        private void BeginStreamSwitchOverlayScrub()
        {
            // Drop the previous picture size immediately so the toast / info row
            // cannot flash the last stream's height before the new one confirms.
            ClearMeasuredPicture();
            if (!_streamSwitchInProgress)
            {
                _streamSwitchInProgress = true;
                ScheduleStreamSwitchScrubTimeout();
            }
            RunOnUiThread(UpdateOverlayFromCurrentStream);
        }

        private void EndStreamSwitchOverlayScrub()
        {
            CancelStreamSwitchScrubTimeout();
            if (!_streamSwitchInProgress)
                return;
            _streamSwitchInProgress = false;
            RunOnUiThread(UpdateOverlayFromCurrentStream);
        }

        /// <summary>
        /// AttachCached can sit in BUFFERING with no READY/first-frame; without a
        /// deadline the overlay stays on "Switching" and hides Buffer % forever.
        /// </summary>
        private void ScheduleStreamSwitchScrubTimeout()
        {
            try
            {
                CancelStreamSwitchScrubTimeout();
                var handler = _overlayHandler;
                if (handler is null)
                    return;
                _streamSwitchScrubTimeout = new Java.Lang.Runnable(() =>
                {
                    try
                    {
                        if (!_streamSwitchInProgress)
                            return;
                        _logger?.LogWarning(
                            "[NativeVideoActivity] Switch overlay scrub timed out — clearing Switching status");
                        EndStreamSwitchOverlayScrub();
                    }
                    catch (Exception ex) { LogIgnored("StreamSwitchScrubTimeout", ex); }
                });
                handler.PostDelayed(_streamSwitchScrubTimeout, 15_000);
            }
            catch (Exception ex) { LogIgnored("ScheduleStreamSwitchScrubTimeout", ex); }
        }

        private void CancelStreamSwitchScrubTimeout()
        {
            try
            {
                var runnable = _streamSwitchScrubTimeout;
                _streamSwitchScrubTimeout = null;
                if (runnable != null)
                    RemoveCallback(_overlayHandler, runnable);
            }
            catch (Exception ex) { LogIgnored("CancelStreamSwitchScrubTimeout", ex); }
        }

        private CancellationToken ReplaceAttachLifetimeToken()
        {
            CancelAttachLifetime();
            var cts = new CancellationTokenSource();
            _attachLifetimeCts = cts;
            return cts.Token;
        }

        private void CancelAttachLifetime()
        {
            var cts = Interlocked.Exchange(ref _attachLifetimeCts, null);
            if (cts is null)
                return;
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }

        public void SwitchToStreamUrl(string m3u8Url) => AttachViaSession(m3u8Url, usedCachedUrl: true);

        private void StopAndReleasePlayer(bool release)
        {
            try
            {
                if (_player == null) return;

                // Closing, releasing or suspended: nothing may react to the IDLE that Stop() causes.
                var lifecycleSuppressed = PlaybackLifecycleRules.SuppressesWaitChrome(_lifecycle);
                if (release || lifecycleSuppressed) StopStatusWatchdog();
                if (release || lifecycleSuppressed) DetachPlayerListener();
                try { _player.PlayWhenReady = false; } catch { }
                try { _player.Pause(); } catch { }
                try { _player.Stop(); } catch { }

                if (release)
                {
                    try
                    {
                        if (_playerListener != null)
                        {
                            _player.RemoveListener(_playerListener);
                        }
                    }
                    catch { }

                    try { _player.Release(); } catch { }
                    _player = null;
                    _playerView = null;
                }
            }
            catch { }
        }

        private void DisposeSubscriptions()
        {
            try { _healthySub?.Dispose(); } catch { }
            _healthySub = null;
            try { _indexSub?.Dispose(); } catch { }
            _indexSub = null;
            try { _gamesSub?.Dispose(); } catch { }
            _gamesSub = null;
            try { if (_geoProbeUpdatedHandler is not null) _geoProbe?.Updated -= _geoProbeUpdatedHandler; } catch { }
            _geoProbeUpdatedHandler = null;
            _geoProbe = null;
            try { if (_vpnExitUpdatedHandler is not null) _vpnExitDescriber?.Updated -= _vpnExitUpdatedHandler; } catch { }
            _vpnExitUpdatedHandler = null;
            _vpnExitDescriber = null;
        }

        private void ReportPlaybackClosed(string message)
        {
            if (_playbackResultReported) return;
            _playbackResultReported = true;
            try { VardyParty.Platforms.Android.AndroidVideoPlayerService.ReportPlaybackResult(new PlaybackResult { Success = false, Message = message }); }
            catch (Exception ex) { LogIgnored("ReportPlaybackResult", ex); }
        }

        public override void Finish()
        {
            BeginClosing();
            base.Finish();
        }

        protected override void OnPause()
        {
            BeginSuspend();
            StopAndReleasePlayer(release: false);
            base.OnPause();
        }

        protected override void OnStop()
        {
            BeginSuspend();
            StopAndReleasePlayer(release: false);
            MatchToastOnStop();
            base.OnStop();
        }

        protected override void OnDestroy()
        {
            try
            {
                PlaybackRecoverySignals.PlayingTokenReady -= OnPlayingTokenReady;
                PlayingPlaylistRedirect.Clear();
                BeginClosing();
                CancelAttachLifetime();
                RemoveCallback(_tickerHandler, _tickerRunnable);
                StopStatusWatchdog();
                RemoveCallback(_streamToastHandler, _streamToastRunnable);
                CancelPictureSizeSettleTick();
                StopVideoInfoRefreshLoop();
                _healthReportTimer?.Dispose();
                _healthReportTimer = null;
                RemoveCallback(_overlayHandler, _overlayHideRunnable);
                VpnReconnectToastOnDestroy();
                PresenceNoticeOnDestroy();
                MatchToastOnDestroy();
                DisposeSubscriptions();
                _switchBack?.Stop();
                StopAndReleasePlayer(release: true);
                try { _switching?.Cleanup(); } catch { }
                ReportPlaybackClosed(PlaybackCloseReasons.ForDestroy(IsChangingConfigurations));
            }
            finally
            {
                base.OnDestroy();
            }
        }

        private static void RemoveCallback(global::Android.OS.Handler? handler, Java.Lang.IRunnable? runnable)
        {
            if (handler is null || runnable is null)
                return;
            handler.RemoveCallbacks(runnable);
        }

        /// <summary>
        /// Natural text width of one ticker copy (glyphs + padding). Used to
        /// size each TextView exactly so the second copy can trail the first.
        /// </summary>
        private static int MeasureTickerCopyWidth(TextView textView)
        {
            try
            {
                var text = textView.Text;
                if (!string.IsNullOrEmpty(text) && textView.Paint is { } paint)
                {
                    var measured = paint.MeasureText(text);
                    if (measured > 0)
                    {
                        return (int)Math.Ceiling(measured) + textView.PaddingLeft + textView.PaddingRight;
                    }
                }
            }
            catch
            {
            }

            textView.Measure(
                global::Android.Views.View.MeasureSpec.MakeMeasureSpec(0, global::Android.Views.MeasureSpecMode.Unspecified),
                global::Android.Views.View.MeasureSpec.MakeMeasureSpec(0, global::Android.Views.MeasureSpecMode.Unspecified));
            return textView.MeasuredWidth;
        }

        /// <summary>
        /// Pin both copies and the track to exact pixel widths, then measure/
        /// layout synchronously. MatchParent parents AT_MOST-measure WrapContent
        /// children to the viewport — without EXACTLY widths the trailing copy
        /// never lays out past the screen edge (Windows measures unconstrained).
        /// </summary>
        private void ApplyTickerCopyLayout()
        {
            if (_tickerText1 == null || _tickerTrack == null)
            {
                return;
            }

            var width = MeasureTickerCopyWidth(_tickerText1);
            if (width <= 0)
            {
                _tickerCopyWidth = 0;
                return;
            }

            _tickerCopyWidth = width;
            SetExactChildWidth(_tickerText1, width);
            if (_tickerText2 != null)
            {
                SetExactChildWidth(_tickerText2, width);
            }

            if (_tickerGap != null)
            {
                SetExactChildWidth(_tickerGap, _tickerGapPx);
            }

            var trackWidth = width + _tickerGapPx + width;
            var trackLp = _tickerTrack.LayoutParameters;
            if (trackLp == null)
            {
                trackLp = new FrameLayout.LayoutParams(
                    trackWidth,
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                    global::Android.Views.GravityFlags.CenterVertical | global::Android.Views.GravityFlags.Left);
            }
            else
            {
                trackLp.Width = trackWidth;
            }

            _tickerTrack.LayoutParameters = trackLp;

            // Sync layout so the first scroll frame already has real glyphs past
            // the viewport — RequestLayout alone left BRAVIA drawing a clipped box.
            var heightSpec = global::Android.Views.View.MeasureSpec.MakeMeasureSpec(
                0,
                global::Android.Views.MeasureSpecMode.Unspecified);
            _tickerTrack.Measure(
                global::Android.Views.View.MeasureSpec.MakeMeasureSpec(trackWidth, global::Android.Views.MeasureSpecMode.Exactly),
                heightSpec);
            var trackHeight = Math.Max(_tickerTrack.MeasuredHeight, 1);
            _tickerTrack.Layout(0, 0, trackWidth, trackHeight);
        }

        private static void SetExactChildWidth(global::Android.Views.View view, int widthPx)
        {
            var lp = view.LayoutParameters;
            if (lp == null)
            {
                lp = new LinearLayout.LayoutParams(widthPx, global::Android.Views.ViewGroup.LayoutParams.WrapContent);
            }
            else
            {
                lp.Width = widthPx;
            }

            view.LayoutParameters = lp;
        }

        private static void PostDelayedCallback(global::Android.OS.Handler? handler, Java.Lang.IRunnable? runnable, long delayMs)
        {
            if (handler is null || runnable is null)
                return;
            handler.PostDelayed(runnable, delayMs);
        }

        private void StartVideoInfoRefreshLoop()
        {
            try
            {
                _videoInfoRefreshHandler ??= new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
                _videoInfoRefreshRunnable ??= new Java.Lang.Runnable(() =>
                {
                    try
                    {
                        if (_chrome?.IsVideoInfoVisible != true && !_isInfoVisible)
                        {
                            StopVideoInfoRefreshLoop();
                            return;
                        }

                        UpdateOverlayFromCurrentStream();
                        PostDelayedCallback(
                            _videoInfoRefreshHandler,
                            _videoInfoRefreshRunnable,
                            (long)PlaybackChromePresenter.VideoInfoRefreshInterval.TotalMilliseconds);
                    }
                    catch (Exception ex) { LogIgnored("VideoInfoRefreshTick", ex); }
                });

                RemoveCallback(_videoInfoRefreshHandler, _videoInfoRefreshRunnable);
                UpdateOverlayFromCurrentStream();
                PostDelayedCallback(
                    _videoInfoRefreshHandler,
                    _videoInfoRefreshRunnable,
                    (long)PlaybackChromePresenter.VideoInfoRefreshInterval.TotalMilliseconds);
            }
            catch (Exception ex) { LogIgnored("StartVideoInfoRefreshLoop", ex); }
        }

        private void StopVideoInfoRefreshLoop()
        {
            try
            {
                RemoveCallback(_videoInfoRefreshHandler, _videoInfoRefreshRunnable);
            }
            catch (Exception ex) { LogIgnored("StopVideoInfoRefreshLoop", ex); }
        }

        // Hide system UI (status bar and navigation bar) for full-screen video experience
        private void HideSystemUI()
        {
            try
            {
                var window = Window;
                if (window == null) return;

                // Phone: Maui.MainTheme used to paint a blue ActionBar (colorPrimary)
                // above the player. NoActionBar removes that; also paint status/nav
                // bars black/transparent so a swipe-back transient strip is not blue.
                // SetStatusBarColor/SetNavigationBarColor are obsolete on API 35+
                // (edge-to-edge); InsetsController.Hide covers that path below.
                window.AddFlags(global::Android.Views.WindowManagerFlags.Fullscreen);
                window.ClearFlags(global::Android.Views.WindowManagerFlags.ForceNotFullscreen);
                if (OperatingSystem.IsAndroidVersionAtLeast(21) && !OperatingSystem.IsAndroidVersionAtLeast(35))
                {
#pragma warning disable CA1422 // obsolete on API 35+; gated above
                    window.SetStatusBarColor(global::Android.Graphics.Color.Transparent);
                    window.SetNavigationBarColor(global::Android.Graphics.Color.Black);
#pragma warning restore CA1422
                }

                // Hide status bar and navigation bar for immersive full-screen video
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    // SetDecorFitsSystemWindows is obsolete on API 35+ where edge-to-edge is the default.
                    if (!OperatingSystem.IsAndroidVersionAtLeast(35))
                        window.SetDecorFitsSystemWindows(false);
                    var controller = window.InsetsController;
                    if (controller != null)
                    {
                        controller.Hide(global::Android.Views.WindowInsets.Type.StatusBars() | global::Android.Views.WindowInsets.Type.NavigationBars());
                        controller.SystemBarsBehavior = (int)global::Android.Views.WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                    }
                }
                else
                {
                    // Android 10 and below - Use SystemUiVisibility flags
#pragma warning disable CS0618 // Type or member is obsolete
                    window.DecorView.SystemUiVisibility = (global::Android.Views.StatusBarVisibility)(
                        global::Android.Views.SystemUiFlags.Fullscreen |
                        global::Android.Views.SystemUiFlags.HideNavigation |
                        global::Android.Views.SystemUiFlags.Immersive |
                        global::Android.Views.SystemUiFlags.ImmersiveSticky |
                        global::Android.Views.SystemUiFlags.LayoutStable |
                        global::Android.Views.SystemUiFlags.LayoutFullscreen |
                        global::Android.Views.SystemUiFlags.LayoutHideNavigation);
#pragma warning restore CS0618
                }

                _logger?.LogInformation("[NativeVideoActivity] System UI hidden for full-screen video");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] Failed to hide system UI");
            }
        }

        public override void OnWindowFocusChanged(bool hasFocus)
        {
            base.OnWindowFocusChanged(hasFocus);
            if (hasFocus)
            {
                // Phone status/nav bars reappear after dialogs or notification shade;
                // re-assert immersive so the blue/system chrome stays gone.
                HideSystemUI();
            }
        }

        private PlaybackMetrics BuildPlaybackMetrics(bool isBuffering = false)
        {
            var metrics = new PlaybackMetrics
            {
                IsBuffering = isBuffering
            };

            try
            {
                var videoSize = _player?.VideoSize;
                if (videoSize != null && videoSize.Width > 0 && videoSize.Height > 0)
                {
                    metrics.Resolution = (videoSize.Width, videoSize.Height);
                    global::Android.Util.Log.Debug("VardyParty", $"[Android] Resolution: {videoSize.Width}x{videoSize.Height}");
                }
                else
                {
                    global::Android.Util.Log.Debug("VardyParty", $"[Android] Resolution not available (VideoSize: {videoSize?.Width}x{videoSize?.Height})");
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("VardyParty", $"[Android] Failed to extract resolution: {ex.Message}");
            }

            try
            {
                var format = _player?.VideoFormat;
                // Same precedence as Windows video-info + health: transfer meter first,
                // then declared format bitrate (HLS often leaves Format.Bitrate unset / -1).
                int? encodingKbps = format is { Bitrate: > 0 } ? format.Bitrate / 1000 : null;
                metrics.BitrateKbps = MeasuredBitrate.ResolveKbps(
                    encodingKbps,
                    amsBitsPerSecond: 0,
                    _transferMeter.BitrateKbps);
                if (metrics.BitrateKbps is int kbps)
                    global::Android.Util.Log.Debug("VardyParty", $"[Android] Bitrate: {kbps} kbps (format={encodingKbps?.ToString() ?? "n/a"} meter={_transferMeter.BitrateKbps?.ToString() ?? "n/a"})");
                else
                    global::Android.Util.Log.Debug("VardyParty", $"[Android] Bitrate not available (Format bitrate: {format?.Bitrate ?? 0}, meter: n/a)");

                // Extract codec information from video format
                if (format != null)
                {
                    metrics.VideoCodec = CodecMimeTypeToFriendlyName(format.SampleMimeType, isAudio: false);
                    if (format.FrameRate > 0)
                    {
                        metrics.Framerate = (int)format.FrameRate;
                        global::Android.Util.Log.Debug("VardyParty", $"[Android] Framerate: {metrics.Framerate} fps");
                    }
                    else
                    {
                        global::Android.Util.Log.Debug("VardyParty", $"[Android] Framerate not available (Format.FrameRate: {format.FrameRate})");
                    }

                    if (!string.IsNullOrEmpty(metrics.VideoCodec))
                    {
                        global::Android.Util.Log.Debug("VardyParty", $"[Android] Video codec: {metrics.VideoCodec}");
                    }
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("VardyParty", $"[Android] Failed to extract video format: {ex.Message}");
            }

            // Extract audio codec from audio format if available
            try
            {
                var audioFormat = _player?.AudioFormat;
                if (audioFormat != null)
                {
                    metrics.AudioCodec = CodecMimeTypeToFriendlyName(audioFormat.SampleMimeType, isAudio: true);
                    if (!string.IsNullOrEmpty(metrics.AudioCodec))
                    {
                        global::Android.Util.Log.Debug("VardyParty", $"[Android] Audio codec: {metrics.AudioCodec}");
                    }
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("VardyParty", $"[Android] Failed to extract audio format: {ex.Message}");
            }

            // Update the service with extracted metrics
            try
            {
                VardyParty.Platforms.Android.AndroidVideoPlayerService.UpdateMetrics(metrics);
            }
            catch (Exception ex) { LogIgnored("UpdateMetrics", ex); }

            return metrics;
        }

        // Marshal a function onto the Android UI thread and return its result as a Task.
        private Task<T> RunOnUiThreadAsync<T>(Func<T> func)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                RunOnUiThread(() =>
                {
                    try { tcs.TrySetResult(func()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
            return tcs.Task;
        }

        private void StartHealthReporting()
        {
            if (_healthReporter == null) return;
            _healthReportTimer?.Dispose();
            _healthReportTimer = new Timer(async _ =>
            {
                try
                {
                    // BuildPlaybackMetrics reads ExoPlayer properties which must be accessed on the
                    // main thread. Marshal the read to the UI thread, then continue on the pool thread.
                    var metrics = await RunOnUiThreadAsync(() => BuildPlaybackMetrics());
                    var window = _session.MetricsWindow;
                    window.ResetIfExpired();
                    if (window.BufferingEvents > 0)
                    {
                        metrics.IsBuffering = true;
                    }

                    var (reportUrl, reportName) = CurrentHealthIdentity();
                    await _healthReporter.ReportPlaybackMetricsAsync(
                        reportUrl, _refererUrl, reportName, metrics: metrics);

                    var generation = CurrentAttachGeneration;
                    var bitrate = metrics.BitrateKbps;
                    var buffering = metrics.IsBuffering;
                    RunOnUiThread(() =>
                        _engine.Raise(MediaEngineEvent.Metrics(generation, bitrate, buffering)));
                }
                catch (Exception ex)
                {
                    LogIgnored("StartHealthReporting", ex);
                }
            }, null, PlaybackPolicy.HealthMetricsInterval, PlaybackPolicy.HealthMetricsInterval);
        }

        private void ReportPlaybackStarted()
        {
            if (_healthReporter == null) return;
            try
            {
                var metrics = BuildPlaybackMetrics();
                var (reportUrl, reportName) = CurrentHealthIdentity();
                _ = _healthReporter.ReportPlaybackStartedAsync(
                    reportUrl, _refererUrl, reportName, metrics: metrics);
            }
            catch (Exception ex)
            {
                LogIgnored("ReportPlaybackStarted", ex);
            }
        }

        private static string? CodecMimeTypeToFriendlyName(string? mimeType, bool isAudio)
        {
            if (string.IsNullOrEmpty(mimeType))
            {
                return null;
            }

            var lower = mimeType.ToLowerInvariant();

            // Extract codec part from MIME type (e.g., "video/avc" -> "avc", "audio/mp4a-latm" -> "mp4a-latm")
            if (lower.Contains("/"))
            {
                var codec = lower.Split('/')[1];

                // Video codecs
                if (!isAudio)
                {
                    return codec switch
                    {
                        "avc" or "avc1" or "avc3" => "H.264",
                        "hevc" or "hev1" or "hvc1" => "H.265",
                        "vp9" => "VP9",
                        "vp8" => "VP8",
                        "av1" => "AV1",
                        "mpeg2" => "MPEG-2",
                        _ => codec
                    };
                }
                else
                {
                    // Audio codecs
                    return codec switch
                    {
                        "mp4a" or "mp4a-latm" => "AAC",
                        "ac-3" => "AC-3",
                        "ec-3" => "E-AC-3",
                        "opus" => "Opus",
                        "vorbis" => "Vorbis",
                        "flac" => "FLAC",
                        "mp3" or "mpeg" => "MP3",
                        "pcm" => "PCM",
                        _ => codec
                    };
                }
            }

            return mimeType;
        }

        private class InternalPlayerListener : Java.Lang.Object, IPlayerListener
        {
            private readonly NativeVideoActivity _activity;
            private bool _metadataReported = false;

            public InternalPlayerListener(NativeVideoActivity activity) => _activity = activity;

            public void OnPlaybackStateChanged(int playbackState)
            {
                // A new prepare has begun (or finished): any earlier error no longer applies.
                if (playbackState == PlayerStateBuffering || playbackState == PlayerStateReady)
                    _activity._playerFaulted = false;

                // READY ends the prepare: clear the flag BEFORE deriving, so the spinner verdict for this very
                // event does not still count a finished prepare as in flight.
                if (playbackState == PlayerStateReady)
                    _activity._isPreparing = false;

                // Status text, spinner and overlay all follow one derivation (PlaybackStatusTracker).
                _activity.RefreshPlaybackStatus();

                // STATE_READY = 3
                if (playbackState == PlayerStateReady)
                {
                    // Do NOT zero _behindLiveWindowRecoveries here. Soft live-edge
                    // recover always returns to READY; resetting on READY made every
                    // BehindLiveWindow look like attempt 1/5 forever (Bravia stop/start
                    // thrash). Budget resets only on a new attach generation — same as
                    // Windows soft-reattach (see PlaybackPolicy.MaxLiveHlsRecoveries).
                    _activity._anticipatingToken = false;
                    // Scrub ("Status: Switching") must not wait for first frame — AttachCached
                    // can buffer forever with no picture, leaving the overlay stuck on Switching
                    // and hiding Buffer %. Video-confirmed still reports via NoteVideoSeen.
                    _activity.EndStreamSwitchOverlayScrub();
                    try
                    {
                        var ahead = _activity._player?.TotalBufferedDuration ?? -1;
                        var pct = _activity.ReadPlaybackBufferPercent();
                        _activity._logger?.LogInformation(
                            "[NativeVideoActivity] Player ready (bufferAhead={AheadMs}ms bufferPct={Pct} liveOffset={Offset}s)",
                            ahead,
                            pct,
                            PlaybackPolicy.DesiredLiveOffsetSeconds);
                    }
                    catch
                    {
                        _activity._logger?.LogInformation("[NativeVideoActivity] Player ready");
                    }
                    _activity._engine.Raise(MediaEngineEvent.Ready(_activity.CurrentAttachGeneration));
                    // Ready is not "working" on Android until a picture shows (audio-only HLS is READY too).
                    _activity.ProbeVideo();
                    // Don't report yet - wait for OnTracksChanged to extract real metadata
                    _activity.StartHealthReporting();
                    // Update overlay UI now that player is ready
                    var info = _activity.BuildOverlayInfoFromCurrentStream();
                    if (info != null)
                    {
                        // Do not copy player.VideoSize here: on READY it can still
                        // be the previous stream. OnVideoSizeChanged is the confirm.
                        _activity.RunOnUiThread(() => _activity.UpdateOverlayText(info));
                    }
                }
                else
                {
                    try
                    {
                        // Rebuild so BufferPercent / status are not stuck on a prior snapshot.
                        var info = _activity.BuildOverlayInfoFromCurrentStream();
                        if (info != null)
                            _activity.RunOnUiThread(() => _activity.UpdateOverlayText(info));
                        else
                        {
                            var last = _activity._lastOverlayInfo;
                            if (last != null)
                                _activity.RunOnUiThread(() => _activity.UpdateOverlayText(last));
                        }
                    }
                    catch (Exception ex) { _activity.LogIgnored("UpdateOverlayOnStateChange", ex); }
                }

                if (playbackState == PlayerStateEnded)
                {
                    _activity._logger?.LogInformation("[NativeVideoActivity] Playback ended");
                    _metadataReported = false;

                    _activity._engine.Raise(MediaEngineEvent.Ended(_activity.CurrentAttachGeneration));
                }
            }

            public void OnTracksChanged(Tracks? tracks)
            {
                // OnTracksChanged is called when the player has parsed the stream tracks and codecs
                // This is when we have REAL metadata, not manifest predictions
                if (!_metadataReported && tracks != null && _activity._player != null)
                {
                    _metadataReported = true;
                    _activity._logger?.LogInformation("[NativeVideoActivity] Tracks changed - metadata available");
                }
            }

            public void OnVideoSizeChanged(VideoSize? videoSize)
            {
                // A real picture size means the stream has video (docs "Audio-only streams").
                try
                {
                    if (videoSize is { Width: > 0, Height: > 0 })
                    {
                        // Confirm a picture immediately; publish the size to the overlay
                        // only after the shared 1s settler so a first-sample flash cannot show.
                        _activity.NoteVideoSeen("size " + videoSize.Width + "x" + videoSize.Height);
                        _activity.RunOnUiThread(() =>
                        {
                            _activity.ObserveDecodedPictureSize(videoSize.Width, videoSize.Height);
                            _activity.UpdateOverlayFromCurrentStream();
                        });
                    }
                }
                catch (Exception ex) { _activity.LogIgnored("OnVideoSizeChanged", ex); }
            }
            public void OnIsLoadingChanged(bool isLoading)
            {
                // isLoading only means "fetching more media" (true for much of a healthy HLS stream, including
                // while READY and playing). It is NOT a buffering signal, so it only triggers a re-derivation.
                try { _activity.RefreshPlaybackStatus(); }
                catch (Exception ex) { _activity.LogIgnored("OnIsLoadingChanged", ex); }
            }
            public void OnAudioAttributesChanged(AndroidX.Media3.Common.AudioAttributes? attributes) { }
            public void OnAudioSessionIdChanged(int audioSessionId) { }
            public void OnAvailableCommandsChanged(AndroidX.Media3.Common.PlayerCommands? availableCommands) { }
            public void OnCues(AndroidX.Media3.Common.Text.CueGroup? cueGroup) { }
            public void OnCues(IList<AndroidX.Media3.Common.Text.Cue>? cues) { }
            public void OnDeviceInfoChanged(AndroidX.Media3.Common.DeviceInfo? deviceInfo) { }
            public void OnIsPlayingChanged(bool isPlaying) => _activity.RefreshPlaybackStatus();
            public void OnMediaItemTransition(MediaItem? mediaItem, int reason) { }
            public void OnMediaMetadataChanged(AndroidX.Media3.Common.MediaMetadata? mediaMetadata) { }
            public void OnMetadata(Metadata? metadata) { }
            public void OnPlayWhenReadyChanged(bool playWhenReady, int reason) => _activity.RefreshPlaybackStatus();
            public void OnPlaybackParametersChanged(PlaybackParameters? playbackParameters) { }
            public void OnPlaybackSuppressionReasonChanged(int playbackSuppressionReason) { }
            public void OnPlayerErrorChanged(PlaybackException? error)
            {
                // ExoPlayer calls this with null to clear the previous error when a new source
                // is prepared. Treat null as a no-op to avoid spurious auto-switches.
                if (error == null) return;
                try
                {
                    if (_activity.TryRecoverBehindLiveWindow(error))
                        return;

                    var message = PlaybackPolicy.ResolvePlayerErrorAfterPlaylistGiveUp(
                        BuildEngineErrorMessage(error),
                        _activity._playlistReloadSession);
                    if (_activity.IsRefusalAlreadyHandled())
                    {
                        _activity._logger?.LogInformation("[NativeVideoActivity] Player error after refused downloads (already handled): {Message}", message);
                        return;
                    }
                    _activity._logger?.LogWarning("[NativeVideoActivity] Player error: {Message}", message);
                    _activity._anticipatingToken = false;
                    _activity._playerFaulted = true;
                    _activity._isPreparing = false;
                    _activity.EndStreamSwitchOverlayScrub();
                    _activity.RefreshPlaybackStatus();
                    _activity._engine.Raise(MediaEngineEvent.Error(_activity.CurrentAttachGeneration, message));
                }
                catch (Exception ex) { _activity.LogIgnored("OnPlayerErrorChanged", ex); }
            }
            public void OnPlaylistMetadataChanged(AndroidX.Media3.Common.MediaMetadata? mediaMetadata) { }
            public void OnPositionDiscontinuity(AndroidX.Media3.Common.PlayerPositionInfo? oldPosition, AndroidX.Media3.Common.PlayerPositionInfo? newPosition, int reason)
            {
                // A seek, live-window slide or item transition moves the position by an arbitrary amount; that
                // jump is not playback progress, so the tracker must forget its position history.
                _activity._statusTracker.Reset();
                _activity.RefreshPlaybackStatus();
            }
            public void OnRenderedFirstFrame()
            {
                try { _activity.NoteVideoSeen("first frame", frameSent: true); }
                catch (Exception ex) { _activity.LogIgnored("OnRenderedFirstFrame", ex); }
            }
            public void OnRepeatModeChanged(int repeatMode) { }
            public void OnSeekBackIncrementChanged(long seekBackIncrementMs) { }
            public void OnSeekForwardIncrementChanged(long seekForwardIncrementMs) { }
            public void OnShuffleModeEnabledChanged(bool shuffleModeEnabled) { }
            public void OnSkipSilenceEnabledChanged(bool skipSilenceEnabled) { }
            public void OnSurfaceSizeChanged(int width, int height) { }
            public void OnTimelineChanged(Timeline? timeline, int reason) { }
            public void OnVolumeChanged(float volume) { }
        }
    }
}
#endif
