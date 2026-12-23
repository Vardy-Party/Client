using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QRCoder;
using VardyParty.Auth;
using VardyParty.Catalog;
using VardyParty.HomeUi;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;

namespace VardyParty;

/// <summary>
/// MAUI-head host for the shared XAML homepage (<c>HomeUi.Views.HomeView</c>),
/// replacing the old BlazorWebView shell (deleted on this branch). The auth
/// and stream-resolution orchestration is the minimal glue ported from the
/// old Blazor Home page: same services, same <see cref="HomeShellViewModel"/>
/// selection rules, same native player wiring.
/// </summary>
public partial class HomeHostPage : ContentPage
{
    private readonly ILogger<HomeHostPage> _logger;
    private readonly HomeViewModel _viewModel;
    private readonly IEnrichedGameService _gameService;
    private readonly IStreamResolutionOrchestrator _orchestrator;
    private readonly INativeVideoPlayerService _videoPlayer;
    private readonly IAuthTokenProvider _authTokens;
    private readonly IAuthLoginService _authLogin;
    private readonly ILocalLanServiceAvailabilityMonitor _lanMonitor;
    private readonly ILocalLanPlayService _localLan;
    private readonly SelectionState _selection;
    private readonly UiSoundService _sounds;
    private readonly MatchEventNotificationPolicy _notifications;
    private readonly IUiSoundPlayer _soundPlayer;
    private readonly Auth0Settings _auth0Settings;
    private readonly HomeShellViewModel _homeShell = new();

    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<IDisposable> _gameFeedSubscriptions = new();
    private IDisposable? _progressSubscription;
    private bool _initialized;
    private bool _isAuthenticated;
    private bool _isAuthenticating;
    private CancellationTokenSource? _authCts;
    private AuthDeviceCode? _deviceCode;

    private string? _serviceError;
    private string? _lanWarning;

    // Stream resolution state (mirrors the old Blazor Home page's fields).
    private bool _isResolvingStreams;
    /// <summary>
    /// True from overlay show until we explicitly hide it. Must NOT track
    /// <see cref="StreamResolutionProgress.IsResolving"/>: the orchestrator's
    /// BehaviorSubject emits an initial IsResolving=false on first subscribe
    /// (and Reset can emit the same), which cleared Back suppression while
    /// the finding-streams modal was still on screen — Back then exited the
    /// app on Android TV instead of canceling discovery.
    /// </summary>
    private bool _resolveOverlayOpen;
    private bool _playbackVisible;
    private bool _resolutionStartClaimed;
    private bool _resolutionExhausted;
    private int _resolutionGeneration;
    private int _resolutionClaimGeneration;
    private readonly object _resolutionOwnership = new();
    private CancellationTokenSource? _resolutionCts;
    private Task? _resolutionTask;

    public HomeHostPage(
        ILogger<HomeHostPage> logger,
        HomeViewModel viewModel,
        IEnrichedGameService gameService,
        IStreamResolutionOrchestrator orchestrator,
        INativeVideoPlayerService videoPlayer,
        IAuthTokenProvider authTokens,
        IAuthLoginService authLogin,
        ILocalLanServiceAvailabilityMonitor lanMonitor,
        ILocalLanPlayService localLan,
        SelectionState selection,
        UiSoundService sounds,
        MatchEventNotificationPolicy notifications,
        IUiSoundPlayer soundPlayer,
        IOptions<Auth0Settings> auth0Settings)
    {
        _logger = logger;
        _viewModel = viewModel;
        _gameService = gameService;
        _orchestrator = orchestrator;
        _videoPlayer = videoPlayer;
        _authTokens = authTokens;
        _authLogin = authLogin;
        _lanMonitor = lanMonitor;
        _localLan = localLan;
        _selection = selection;
        _sounds = sounds;
        _notifications = notifications;
        _soundPlayer = soundPlayer;
        _auth0Settings = auth0Settings.Value;

        // Hand the Leanback TV detection (MainApplication) to the shared view
        // BEFORE InitializeComponent builds it: HomeView seeds the layout
        // class synchronously when BindingContext lands, so the first frame
        // already renders TV metrics instead of Desktop-then-zoom.
        HomeUi.Views.HomeView.KnownTelevision = MauiProgram.IsTv;

        InitializeComponent();
        BindingContext = _viewModel;

        _viewModel.GamePicked += OnGamePicked;
        _viewModel.GamesUpdated += count =>
            _logger.LogInformation("[HomeHost] Games updated count={Count}", count);
        _viewModel.SignOutRequested += () => _ = SignOutAsync();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HomeViewModel.IsMenuOpen))
            {
                UpdateBackSuppression();
            }
        };

        // Suppress all UI blips while the native player is on screen; when it
        // goes away, run the same resume-after-player decision the old Blazor Home page took
        // in OnAfterRenderAsync.
        _videoPlayer.PlaybackVisibilityChanged += OnPlaybackVisibilityChanged;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();

        // Re-sync Back suppression with actual overlay state whenever the page
        // (re)appears — the Android flags are process-lifetime statics and must
        // never outlive the overlays that set them.
        UpdateBackSuppression();

        if (_initialized)
        {
            // Returning from NativeVideoActivity (or any pause): ExoPlayer
            // takes the mixer and SoundPool stays silent until rebuilt.
            // Field: ticks dead until Settings → UI sounds was toggled.
            PlaybackAudioSession.Apply(playbackVisible: false, _sounds, _soundPlayer);
            // The page is a singleton, so a day-later reopen of the same
            // process never runs InitializeAuthAsync again. A dead session
            // otherwise stays on the empty board.
            _ = RecheckAuthOnResumeAsync();
            return;
        }

        _initialized = true;

        // SoundPool brings up MediaCodec decoders; doing that during the first
        // paint on the 32-bit TV raced the homepage layout and ANR'd (Signal
        // Catcher / kick to Android home). Wait until the shell has had time
        // to draw, then load on a background thread.
        _ = DelayThenInitSoundsAsync();

#if ANDROID
        try
        {
            var remote = MainActivity.RemoteKeyHandler;
            remote.OnBack -= AndroidBackHandler;
            remote.OnBack += AndroidBackHandler;
            remote.OnMenu -= AndroidMenuHandler;
            remote.OnMenu += AndroidMenuHandler;
        }
        catch
        {
        }
#endif

        _subscriptions.Add(_lanMonitor.WarningStream.Subscribe(ApplyLanWarning));
        _subscriptions.Add(_lanMonitor.FoundStream.Subscribe(ApplyLocalServiceFound));

        // Yield past the first layout pass before Keystore + catalog start —
        // SecureStorage on Android can stall while the main thread is jammed,
        // and auth+feed kickoff must not compete with first paint.
        _ = InitializeAuthAfterFirstFrameAsync();
    }

    private async Task DelayThenInitSoundsAsync()
    {
        try
        {
            // TV: SoundPool decode contended with cold-start BBC parse / GC —
            // wait past first paint + enrichment burst before bringing up the
            // pool (field: 10s all-at-once load timed out → silent UI).
            var delay = MauiProgram.IsTv ? TimeSpan.FromSeconds(18) : TimeSpan.FromSeconds(5);
            await Task.Delay(delay);
            await _soundPlayer.InitializeAsync();

            // One retry if the first attempt lost the race to Yield/timeout.
            if (MauiProgram.IsTv)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                await _soundPlayer.InitializeAsync();
            }
        }
        catch
        {
            // Sounds stay silent; RecoverDevice / Settings toggle can retry.
        }
    }

    private async Task InitializeAuthAfterFirstFrameAsync()
    {
        try
        {
            // Two dispatcher turns + a short delay: let MAUI attach handlers and
            // paint the loading shell (spinning crest) before Keystore work.
            await MainThread.InvokeOnMainThreadAsync(static () => { });
            await Task.Delay(250);
            await InitializeAuthAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HomeHost] Deferred initialize failed");
        }
    }

    private async Task InitializeAuthAsync()
    {
        _logger.LogInformation("[HomeHost] Initialize start");
        // SecureStorage/Keystore must not ride the UI sync context during cold
        // start — on the TV it waited behind multi-second layout Daveys and
        // helped the system decide the app was ANR.
        _isAuthenticated = await Task.Run(_authTokens.IsAuthenticatedAsync).ConfigureAwait(true);
        _viewModel.CanSignOut = _isAuthenticated;
        if (_isAuthenticated)
        {
            _viewModel.RefreshRemoteComputeAccess();
        }

        if (_isAuthenticated)
        {
            StartGamesFeed();
            SetAuthOverlayVisible(false);
        }
        else
        {
            ShowUnauthenticatedOverlay();
        }

        _logger.LogInformation("[HomeHost] Initialize complete (authenticated={Authenticated})", _isAuthenticated);
    }

    private bool IsAuth0Configured() =>
        !string.IsNullOrWhiteSpace(_auth0Settings.Domain)
        && !string.IsNullOrWhiteSpace(_auth0Settings.ClientId);

    private void ShowUnauthenticatedOverlay(string? status = null)
    {
        var configured = IsAuth0Configured();
        if (!configured)
        {
            _logger.LogWarning(
                "[HomeHost] Auth0 not configured; hiding Sign in. Domain/ClientId empty in this build.");
        }

        PostUi(() =>
        {
            AuthOverlay.IsVisible = true;
            DeviceCodePanel.IsVisible = false;

            if (configured)
            {
                AuthWelcomeLabel.IsVisible = true;
                AuthWelcomeLabel.Text = "Welcome — please sign in to browse today's matches.";
                SignInButton.IsVisible = true;
                SignInButton.IsEnabled = true;
                SignInButton.Text = "Sign in — Continue";
                AuthStatusLabel.Text = status ?? string.Empty;
                AuthStatusLabel.IsVisible = !string.IsNullOrWhiteSpace(status);
                SignInButton.Focus();
                return;
            }

            AuthWelcomeLabel.Text = string.Empty;
            AuthWelcomeLabel.IsVisible = false;
            SignInButton.IsVisible = false;
            SignInButton.IsEnabled = false;
            AuthStatusLabel.Text = "Missing configuration.";
            AuthStatusLabel.IsVisible = true;
        });
    }

    private void StartGamesFeed()
    {
        StopGamesFeed();
        _gameFeedSubscriptions.Add(_gameService.GamesStream.Subscribe(dict => _viewModel.UpdateGames(dict)));
        _gameFeedSubscriptions.Add(_gameService.ErrorStream.Subscribe(error =>
        {
            _serviceError = error;
            _viewModel.SetServiceError(error);
        }));
        _gameFeedSubscriptions.Add(_gameService.CatalogUnauthorized.Subscribe(unit =>
        {
            _ = HandleCatalogUnauthorizedAsync();
        }));

        (_gameService as EnrichedGameService)?.StartBackgroundPolling();
    }

    private void StopGamesFeed()
    {
        foreach (var subscription in _gameFeedSubscriptions)
        {
            subscription.Dispose();
        }

        _gameFeedSubscriptions.Clear();
    }

    private async Task RecheckAuthOnResumeAsync()
    {
        var decision = await DecideSessionRecoveryAsync(
            CatalogSessionRecovery.AfterResume,
            "[HomeHost] Authentication check on resume failed");
        ApplySessionRecovery(decision, "Session missing on resume");
    }

    private async Task HandleCatalogUnauthorizedAsync()
    {
        var decision = await DecideSessionRecoveryAsync(
            CatalogSessionRecovery.AfterCatalogUnauthorized,
            "[HomeHost] Authentication check after catalog 401 failed");
        ApplySessionRecovery(decision, "Catalog unauthorized");
    }

    private async Task<CatalogSessionRecovery.Decision> DecideSessionRecoveryAsync(
        Func<bool, bool, CatalogSessionRecovery.Probe, CatalogSessionRecovery.Decision> decide,
        string failureLog)
    {
        var showingSignedInHome = _isAuthenticated;
        var signInInProgress = _isAuthenticating;
        var probe = CatalogSessionRecovery.Probe.SignedOut;
        if (showingSignedInHome && !signInInProgress)
        {
            probe = await ReadAuthProbeAsync(failureLog).ConfigureAwait(true);
        }

        return decide(showingSignedInHome, signInInProgress, probe);
    }

    private async Task<CatalogSessionRecovery.Probe> ReadAuthProbeAsync(string failureLog)
    {
        try
        {
            var authenticated = await Task.Run(_authTokens.IsAuthenticatedAsync).ConfigureAwait(true);
            return authenticated
                ? CatalogSessionRecovery.Probe.StillSignedIn
                : CatalogSessionRecovery.Probe.SignedOut;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Failure}", failureLog);
            return CatalogSessionRecovery.Probe.CheckFailed;
        }
    }

    private void ApplySessionRecovery(CatalogSessionRecovery.Decision decision, string signInReason)
    {
        if (decision.OpenSignIn)
        {
            TransitionToSignIn(signInReason);
            return;
        }

        if (!decision.ShowRecoveryBanner)
        {
            return;
        }

        // Refresh token is still present; a transient refresh miss must not
        // wipe the board or kick the user to sign-in.
        _serviceError = CatalogSessionRecovery.RefreshFailureBanner;
        _viewModel.SetServiceError(_serviceError);
    }

    private void TransitionToSignIn(string reason)
    {
        if (!_isAuthenticated)
            return;

        _logger.LogWarning("[HomeHost] {Reason}; showing sign-in", reason);
        _isAuthenticated = false;
        _selection.CurrentGame = null;
        try
        {
            _homeShell.ClearSelection();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HomeHost] ClearSelection during session expiration failed");
        }

        PostUi(() =>
        {
            _viewModel.CanSignOut = false;
            _viewModel.RefreshRemoteComputeAccess();
        });
        StopGamesFeed();
        _viewModel.UpdateGames(new Dictionary<string, List<Game>>());
        ShowUnauthenticatedOverlay("Your session expired. Sign in to see today's matches.");
    }

    /// <summary>Service errors outrank the LAN warning on the shared banner.</summary>
    private void PushErrorBanner()
    {
        _viewModel.SetServiceError(_serviceError);
        _viewModel.SetLanWarning(_lanWarning);
    }

    // ---------------------------------------------------------------- auth --

    private async void OnSignInClicked(object? sender, EventArgs e) => await StartSignInAsync();

    private void OnCancelSignInClicked(object? sender, EventArgs e) => CancelSignIn();

    private async Task StartSignInAsync()
    {
        if (_isAuthenticating) return;

        if (!IsAuth0Configured())
        {
            ShowUnauthenticatedOverlay();
            return;
        }

        _logger.LogInformation("[HomeHost] Sign in pressed (IsTv={IsTv})", MauiProgram.IsTv);
        _isAuthenticating = true;
        _deviceCode = null;
        PostUi(() =>
        {
            SignInButton.IsEnabled = false;
            SignInButton.Text = "Signing in…";
            SetAuthStatus(null);
        });

        try
        {
            if (MauiProgram.IsTv)
            {
                await SignInWithDeviceCodeAsync();
            }
            else
            {
                // Desktop: browser only (packaged WebAuthenticator, then loopback PKCE inside
                // Auth0AuthService). Device-code is TV-only — do not surprise desktop users.
                var result = await _authLogin.LoginInteractiveAsync();
                if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.AccessToken))
                {
                    OnSignedIn();
                }
                else if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    SetAuthStatus(result.Error);
                }
            }
        }
        catch (OperationCanceledException)
        {
            SetAuthStatus("Sign-in canceled.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HomeHost] Sign-in failed");
            SetAuthStatus(string.IsNullOrWhiteSpace(ex.Message) ? "Sign-in failed." : ex.Message);
        }
        finally
        {
            _isAuthenticating = false;
            _deviceCode = null;
            UpdateBackSuppression();
            PostUi(() =>
            {
                DeviceCodePanel.IsVisible = false;
                SignInButton.IsEnabled = true;
                SignInButton.Text = "Sign in — Continue";
            });
        }
    }

    private async Task SignInWithDeviceCodeAsync()
    {
        var deviceLogin = await _authLogin.StartDeviceLoginAsync();
        if (deviceLogin == null)
        {
            SetAuthStatus("Unable to start device sign-in.");
            return;
        }

        _deviceCode = deviceLogin.DeviceCode;
        ShowDeviceCode(_deviceCode);
        UpdateBackSuppression();

        _authCts?.Cancel();
        _authCts = new CancellationTokenSource();

        var result = await _authLogin.PollDeviceLoginAsync(deviceLogin.DeviceCode, _authCts.Token);
        if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.AccessToken))
        {
            OnSignedIn();
        }
        else if (!string.IsNullOrWhiteSpace(result.Error))
        {
            SetAuthStatus(result.Error);
        }
    }

    private void OnSignedIn()
    {
        _isAuthenticated = true;
        _viewModel.CanSignOut = true;
        _viewModel.RefreshRemoteComputeAccess();
        SetAuthStatus(null);
        StartGamesFeed();
        SetAuthOverlayVisible(false);
#if WINDOWS
        // Browser login leaves the Auth0 tab focused; reclaim the main window.
        Platforms.Windows.WindowsAppForeground.BringMainWindowToFront();
#endif
    }

    private void CancelSignIn()
    {
        _authCts?.Cancel();
        _deviceCode = null;
        _isAuthenticating = false;
        UpdateBackSuppression();
        SetAuthStatus("Sign-in canceled.");
        PostUi(() =>
        {
            DeviceCodePanel.IsVisible = false;
            SignInButton.IsEnabled = true;
            SignInButton.Text = "Sign in — Continue";
            SignInButton.Focus();
        });
    }

    private async Task SignOutAsync()
    {
        _logger.LogInformation("[HomeHost] Signing out");
        try
        {
            _authCts?.Cancel();
        }
        catch
        {
        }

        _authCts = null;
        _isAuthenticating = false;
        _deviceCode = null;
        UpdateBackSuppression();

        await _authTokens.LogoutAsync();

        StopGamesFeed();

        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        _progressSubscription?.Dispose();
        _progressSubscription = null;
        _orchestrator.Reset();

        _serviceError = null;
        _lanWarning = null;
        _selection.CurrentGame = null;
        _homeShell.ClearSelection();
        _isAuthenticated = false;

        PostUi(() =>
        {
            _viewModel.CanSignOut = false;
            _viewModel.RefreshRemoteComputeAccess();
            _viewModel.CloseMenu();
            _viewModel.UpdateGames(null);
            _viewModel.ClearErrors();
            _viewModel.ResetScoreObservations();
            SetAuthOverlayVisible(true);
        });

        // The LAN warning stream keeps running across sign-in sessions.
        _subscriptions.Add(_lanMonitor.WarningStream.Subscribe(ApplyLanWarning));
        _subscriptions.Add(_lanMonitor.FoundStream.Subscribe(ApplyLocalServiceFound));
    }

    private void ShowDeviceCode(AuthDeviceCode deviceCode)
    {
        var target = string.IsNullOrWhiteSpace(deviceCode.VerificationUriComplete)
            ? deviceCode.VerificationUri
            : deviceCode.VerificationUriComplete;

        byte[]? qrPng = null;
        try
        {
            using var qrGenerator = new QRCodeGenerator();
            var qrData = qrGenerator.CreateQrCode(target ?? string.Empty, QRCodeGenerator.ECCLevel.Q);
            qrPng = new PngByteQRCode(qrData).GetGraphic(20);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HomeHost] Failed to generate QR code locally");
        }

        PostUi(() =>
        {
            DeviceCodeLabel.Text = $"Code {deviceCode.UserCode}";
            DeviceUriLabel.Text = $"Scan the QR code, or open {target}";
            DeviceQrImage.Source = qrPng == null
                ? null
                : ImageSource.FromStream(() => new MemoryStream(qrPng));
            DeviceQrImage.IsVisible = qrPng != null;
            DeviceCodePanel.IsVisible = true;
            CancelSignInButton.Focus();
        });
    }

    private void SetAuthOverlayVisible(bool visible) => PostUi(() =>
    {
        AuthOverlay.IsVisible = visible;
        if (visible && SignInButton.IsVisible && SignInButton.IsEnabled)
        {
            SignInButton.Focus();
        }
        else if (!visible)
        {
            HomeSurface.NotifyAuthOverlayHidden();
        }
    });

    private void SetAuthStatus(string? message) => PostUi(() =>
    {
        AuthStatusLabel.Text = message ?? string.Empty;
        AuthStatusLabel.IsVisible = !string.IsNullOrWhiteSpace(message);
    });

    // --------------------------------------------------- stream resolution --

    private void ApplyLanWarning(string? warning)
    {
        if (_localLan.UsesRemoteCompute)
        {
            warning = null;
        }

        if (warning is null && StreamResolutionOutcomeUx.ClearsWhenLocalServiceIsBack(_serviceError))
        {
            _serviceError = null;
            _viewModel.SetServiceError(null);
        }

        if (warning is null && string.IsNullOrWhiteSpace(_lanWarning))
        {
            return;
        }

        _lanWarning = warning;
        _viewModel.SetLanWarning(warning);
    }

    private void ApplyLocalServiceFound(bool found) =>
        _viewModel.SetLocalServiceFound(found);

    private void OnGamePicked(Game game) => _ = StartStreamResolutionAsync(game);

    private async Task StartStreamResolutionAsync(Game game)
    {
        _logger.LogInformation(
            "[HomeHost] Starting stream resolution for {Home} vs {Away}", game.DisplayHome, game.DisplayAway);

        if (_localLan.UsesRemoteCompute)
        {
            if (!string.IsNullOrWhiteSpace(_lanWarning))
            {
                _lanWarning = null;
                _viewModel.SetLanWarning(null);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_lanWarning))
        {
            _logger.LogInformation("[HomeHost] Refusing stream resolution: local service unavailable ({Warning})", _lanWarning);
            _serviceError = StreamResolutionOutcomeUx.PickRefused(_lanWarning);
            PushErrorBanner();
            _sounds.Play(UiSound.Error);
            return;
        }

        if (_resolutionStartClaimed || _resolutionTask is { IsCompleted: false })
        {
            var sameGame = _homeShell.SelectedGame != null
                && HomePlaybackIntent.SameGame(_homeShell.SelectedGame, game);
            if (HomePlaybackIntent.ShouldIgnoreRepick(sameGame, _resolutionExhausted))
            {
                _logger.LogInformation("[HomeHost] Stream resolution already running for this game");
                return;
            }

            _resolutionCts?.Cancel();
        }

        int generation;
        lock (_resolutionOwnership)
        {
            generation = Interlocked.Increment(ref _resolutionGeneration);
            _resolutionClaimGeneration = generation;
            _resolutionStartClaimed = true;
            _isResolvingStreams = true;
            _resolveOverlayOpen = true;
            _resolutionExhausted = false;
        }

        _homeShell.OnUserPicked(game);
        _selection.CurrentGame = game;
        // Suppress Back before the overlay paints — finding-streams can take
        // seconds and Back must cancel discovery, never FinishAndRemoveTask.
        UpdateBackSuppression();
        ShowResolveOverlay($"{game.DisplayHome} v {game.DisplayAway}", generation);

        _progressSubscription ??= _orchestrator.ProgressUpdated.Subscribe(progress =>
        {
            if (progress.HealthyStreams > 0)
            {
                _homeShell.MarkPlayerSessionStarted();
            }

            // A posted progress callback can outlive Back. Re-read under the
            // same lock Cancel uses, and do not put the resolving flag back.
            var progressGeneration = Volatile.Read(ref _resolutionGeneration);
            lock (_resolutionOwnership)
            {
                if (!HomeFindingStreamsPolicy.ShouldPaintFindingOverlay(
                        progressGeneration, _resolutionGeneration))
                {
                    return;
                }

                if (!_resolveOverlayOpen && !_resolutionStartClaimed)
                    return;

                _isResolvingStreams = progress.IsResolving || _resolveOverlayOpen;
            }

            UpdateResolveOverlay(progress, progressGeneration);
        });

        if (!TryContinueResolutionStart(generation, out var searchToken))
            return;

        _resolutionTask = Task.Run(async () =>
        {
            try
            {
                var outcome = await _orchestrator.StartAsync(game, _videoPlayer, searchToken);
                if (generation != Volatile.Read(ref _resolutionGeneration))
                {
                    return;
                }

                _resolutionExhausted = true;
                _viewModel.NoteSearchOutcome(game, outcome);

                var plan = StreamResolutionOutcomeUx.Plan(outcome);
                if (plan.ClearSelection)
                {
                    _selection.CurrentGame = null;
                    _homeShell.ClearSelection();
                }

                if (plan.ErrorMessage != null)
                {
                    ShowStreamPlaybackError(plan.ErrorMessage);
                }
            }
            catch (OperationCanceledException)
            {
                // Player close may cancel the resolution CTS; mark exhausted so
                // TryResumeAfterPlayer does not restart finding-streams.
                _resolutionExhausted = true;
                _logger.LogInformation("[HomeHost] Stream resolution cancelled");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[HomeHost] Error during stream resolution");
                if (generation != Volatile.Read(ref _resolutionGeneration))
                {
                    return;
                }

                _resolutionExhausted = true;
                _selection.CurrentGame = null;
                _homeShell.ClearSelection();
                ShowStreamPlaybackError(StreamResolutionOutcomeUx.PlanException(ex.Message).ErrorMessage);
            }
            finally
            {
                var clearOwnedSession = false;
                lock (_resolutionOwnership)
                {
                    if (generation == _resolutionGeneration)
                    {
                        _resolutionStartClaimed = false;
                        _isResolvingStreams = false;
                        _resolveOverlayOpen = false;
                        if (_resolutionClaimGeneration == generation)
                            _resolutionClaimGeneration = 0;
                        clearOwnedSession = true;
                    }
                }

                if (clearOwnedSession)
                {
                    _viewModel.OnStreamResolutionEnded();
                    // Hide + unsuppress together on the UI thread. Clearing
                    // OverlaySuppression before ResolveOverlay.IsVisible=false
                    // left a window where finding-streams was still on screen
                    // but Back called FinishAndRemoveTask (Android TV field).
                    PostUi(() =>
                    {
                        if (!HomeFindingStreamsPolicy.ShouldPaintFindingOverlay(
                                generation, Volatile.Read(ref _resolutionGeneration)))
                        {
                            return;
                        }

                        ResolveOverlay.IsVisible = false;
                        HoldScreen(ScreenAwakePolicy.Hold(findingStreams: false, playing: _playbackVisible));
                        UpdateBackSuppression();
                        TryResumeAfterPlayer();
                    });
                }
            }
        });

        await Task.CompletedTask;
    }

    private void CancelStreamDiscoveryFromUser(bool playCancelSound = true, bool restoreOverlayFocus = true)
    {
        try
        {
            _resolutionCts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _orchestrator.Reset();
        }
        catch
        {
        }

        _progressSubscription?.Dispose();
        _progressSubscription = null;
        lock (_resolutionOwnership)
        {
            Interlocked.Increment(ref _resolutionGeneration);
            _resolutionClaimGeneration = 0;
            _resolutionStartClaimed = false;
            _resolutionExhausted = true;
            _isResolvingStreams = false;
            _resolveOverlayOpen = false;
        }

        _selection.CurrentGame = null;
        _homeShell.ClearSelection();
        _viewModel.OnStreamResolutionEnded();
#if ANDROID
        // This Back already belonged to the overlay — arm exit grace before
        // suppression drops, so a repeat press against a stale frame cannot
        // FinishAndRemoveTask.
        try
        {
            MainActivity.NoteOverlayBackConsumed();
        }
        catch
        {
        }
#endif
        if (playCancelSound)
            _sounds.Play(UiSound.Back);
        _logger.LogInformation("[HomeHost] Stream discovery cancelled by user");

        PostUi(() =>
        {
            ResolveOverlay.IsVisible = false;
            HoldScreen(ScreenAwakePolicy.Hold(findingStreams: false, playing: _playbackVisible));
            UpdateBackSuppression();
            // Overlay Cancel held focus — without this, Android TV lands on
            // the Menu button instead of the game that opened finding-streams.
            // Leaving the player restores via RestoreFocusAfterStreamExit
            // instead: the watched game, or the first card if it has finished.
            if (restoreOverlayFocus)
            {
                HomeSurface.RestoreFocusAfterOverlay();
            }
        });
    }

    /// <summary>
    /// User left the native player — cancel in-flight finding-streams (and the
    /// headed Chrome <c>/mp</c> it owns) and dismiss the modal.
    /// </summary>
    private void StopFindingStreamsAfterPlaybackLeft()
    {
        // Always terminal for this pick so TryResumeAfterPlayer cannot restart.
        _resolutionExhausted = true;
        var watched = _selection.CurrentGame ?? _homeShell.SelectedGame;
        _logger.LogInformation("[HomeHost] Stopping finding-streams after playback left");
        CancelStreamDiscoveryFromUser(playCancelSound: false, restoreOverlayFocus: false);
        PostUi(() => HomeSurface.RestoreFocusAfterStreamExit(watched));
    }

    private void OnResolveCancelClicked(object? sender, EventArgs e) => CancelStreamDiscoveryFromUser();

    private async void OnPlaybackVisibilityChanged(object? sender, bool visible)
    {
        _playbackVisible = visible;
        HoldScreen(ScreenAwakePolicy.Hold(findingStreams: _resolveOverlayOpen, playing: visible));
        PlaybackAudioSession.Apply(visible, _sounds, _soundPlayer);

        // The homepage stops being the active surface while a stream plays:
        // match events downgrade to toast-only (no sting) per the
        // notification policy table.
        _notifications.IsPlaybackActive = visible;
        if (!visible)
        {
            // Source-error closes must leave the resolution token alive so the
            // fresh-playlist retry can finish. Viewer Back still cancels.
            if (HomeFindingStreamsPolicy.PlaybackHideShouldCancelResolution(_videoPlayer.LastPlaybackResult))
                StopFindingStreamsAfterPlaybackLeft();

            var authenticated = false;
            try
            {
                authenticated = await Task.Run(_authTokens.IsAuthenticatedAsync);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[HomeHost] Authentication check after playback failed");
            }

            if (!authenticated)
            {
                TransitionToSignIn("Authentication expired or invalidated during playback");
                return;
            }

            PostUi(TryResumeAfterPlayer);
        }
    }

    /// <summary>Same decision the old Blazor Home page made after the native player closed.</summary>
    private void TryResumeAfterPlayer()
    {
        if (!_isAuthenticated)
        {
            return;
        }

        try
        {
            var resolutionActive = _isResolvingStreams
                || _resolutionStartClaimed
                || _resolutionTask is { IsCompleted: false };
            var resume = _homeShell.DecideResumeAfterPlayer(resolutionActive, _selection.CurrentGame, _resolutionExhausted, _isAuthenticated);
            if (resume == ResumeAfterPlayerAction.Clear)
            {
                _selection.CurrentGame = null;
                _homeShell.ClearSelection();
            }
            else if (resume == ResumeAfterPlayerAction.Resume && _homeShell.SelectedGame != null)
            {
                _logger.LogInformation(
                    "[HomeHost] Resuming stream resolution after native player for {Home} vs {Away}",
                    _homeShell.SelectedGame.DisplayHome, _homeShell.SelectedGame.DisplayAway);
                _ = StartStreamResolutionAsync(_homeShell.SelectedGame);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HomeHost] Resume-after-player check failed");
        }
    }

    /// <summary>
    /// The window flag is a view change, so it runs on the UI thread. Playback
    /// visibility arrives on a pool thread, and a flag change from there aborts
    /// the process.
    /// </summary>
    private void HoldScreen(bool on)
    {
#if ANDROID
        ScreenAwakePolicy.Apply(on, PostUi, AndroidScreenAwake.Set);
#else
        _ = on;
#endif
    }

    /// <summary>
    /// Queues this attempt only when it is still the current generation.
    /// The CTS swap happens in that same decision. A lost start either clears
    /// flags it still owns, or leaves a cancel / newer claim untouched and
    /// does not start a search.
    /// </summary>
    private bool TryContinueResolutionStart(int generation, out CancellationToken searchToken)
    {
        searchToken = default;
        CancellationTokenSource? abandoned = null;
        var abortAndClear = false;
        lock (_resolutionOwnership)
        {
            switch (HomeFindingStreamsPolicy.DecideResolutionStart(
                        generation,
                        _resolutionGeneration,
                        _resolutionClaimGeneration))
            {
                case HomeResolutionStartDisposition.Continue:
                    abandoned = _resolutionCts;
                    var next = new CancellationTokenSource();
                    _resolutionCts = next;
                    searchToken = next.Token;
                    break;
                case HomeResolutionStartDisposition.AbortAndClear:
                    _resolutionClaimGeneration = 0;
                    _resolutionStartClaimed = false;
                    _isResolvingStreams = false;
                    _resolveOverlayOpen = false;
                    _selection.CurrentGame = null;
                    abortAndClear = true;
                    break;
                default:
                    return false;
            }
        }

        abandoned?.Cancel();
        if (!abortAndClear)
            return true;

        try
        {
            _homeShell.ClearSelection();
        }
        catch
        {
        }

        PostUi(() =>
        {
            if (Volatile.Read(ref _resolutionClaimGeneration) != 0)
                return;

            ResolveOverlay.IsVisible = false;
            HoldScreen(ScreenAwakePolicy.Hold(findingStreams: false, playing: _playbackVisible));
            UpdateBackSuppression();
        });
        _logger.LogInformation("[HomeHost] Stream resolution start superseded before search began");
        return false;
    }

    private void ShowResolveOverlay(string subtitle, int generation) => PostUi(() =>
    {
        lock (_resolutionOwnership)
        {
            if (!HomeFindingStreamsPolicy.ShouldPaintFindingOverlay(
                    generation, _resolutionGeneration))
            {
                return;
            }

            _resolveOverlayOpen = true;
        }

        ResolveTitleLabel.Text = "Finding streams...";
        ResolveStatusLabel.Text = subtitle;
        ResolveStatusLabel.IsVisible = true;
        ApplyResolveWaitVisual(indeterminate: true, fraction: 0);
        var count = StreamResolveOverlayProgress.FormatCountLabel(
            streamsTested: 0, healthyStreams: 0, totalStreams: 0, indeterminate: true);
        ResolveCountLabel.Text = count;
        ResolveCountLabel.IsVisible = count.Length > 0;
        ResolveOverlay.IsVisible = true;
        HoldScreen(ScreenAwakePolicy.Hold(findingStreams: true, playing: _playbackVisible));
        // Re-assert suppression on the UI thread with the overlay actually
        // visible — covers any race where a prior session's finally cleared
        // flags before this paint. The open flag itself was published under
        // the ownership lock, with the generation check.
        UpdateBackSuppression();
        ResolveCancelButton.Focus();
    });

    private void UpdateResolveOverlay(StreamResolutionProgress progress, int generation) => PostUi(() =>
    {
        bool showOverlay;
        lock (_resolutionOwnership)
        {
            if (!HomeFindingStreamsPolicy.ShouldPaintFindingOverlay(
                    generation, _resolutionGeneration))
            {
                return;
            }

            showOverlay = _resolveOverlayOpen;
        }

        var isNoHealthy = StreamResolveOverlayProgress.IsExhaustedStatus(progress.Status);
        var indeterminate = StreamResolveOverlayProgress.IsIndeterminate(progress.TotalStreams, isNoHealthy);

        ResolveTitleLabel.Text = isNoHealthy
            ? string.Empty
            : progress.Status == "Playing..." ? "Now Playing" : "Finding streams...";
        ResolveTitleLabel.IsVisible = ResolveTitleLabel.Text.Length > 0;
        var detail = StreamResolveOverlayProgress.DetailLine(progress.Status);
        if (detail is not null)
        {
            ResolveStatusLabel.Text = detail;
            ResolveStatusLabel.IsVisible = true;
        }

        ApplyResolveWaitVisual(
            indeterminate,
            StreamResolveOverlayProgress.Fraction(progress.StreamsTested, progress.TotalStreams));
        var count = StreamResolveOverlayProgress.FormatCountLabel(
            progress.StreamsTested,
            progress.HealthyStreams,
            progress.TotalStreams,
            indeterminate,
            progress.SameStreamPages);
        ResolveCountLabel.Text = count;
        ResolveCountLabel.IsVisible = count.Length > 0;
        // Keep the modal up for the whole owned session — progress.IsResolving
        // alone can go false while we still owe the user a cancelable overlay.
        // showOverlay was read under the ownership lock with the generation.
        ResolveOverlay.IsVisible = showOverlay;
        UpdateBackSuppression();
    });

    /// <summary>
    /// MAUI <c>ProgressBar</c> has no <c>IsIndeterminate</c> (CS1061 on
    /// net11.0-android). Spin an <c>ActivityIndicator</c> until the resolver
    /// publishes a candidate total, then show the determinate bar.
    /// </summary>
    private void ApplyResolveWaitVisual(bool indeterminate, double fraction)
    {
        ResolveActivityIndicator.IsVisible = indeterminate;
        ResolveActivityIndicator.IsRunning = indeterminate;
        ResolveProgressBar.IsVisible = !indeterminate;
        ResolveProgressBar.Progress = fraction;
    }

    private void ShowStreamPlaybackError(string? message)
    {
        _serviceError = message ?? "Stream unavailable";
        PushErrorBanner();
        _isResolvingStreams = false;
        _resolveOverlayOpen = false;
        PostUi(() =>
        {
            ResolveOverlay.IsVisible = false;
        });
    }

    // ------------------------------------------------------------- android --

#if ANDROID
    /// <summary>
    /// Consume hardware Back for an open homepage overlay. MainActivity must
    /// call this before <c>FinishAndRemoveTask</c> — the static suppression
    /// tracker can lag a frame behind the finding-streams modal, and the
    /// OnBackPressed ExitApp path never reaches the OnBack multicast.
    /// </summary>
    /// <returns>True when Back was handled (do not exit the app).</returns>
    public bool TryHandleHardwareBack()
    {
        if (_viewModel.IsMenuOpen)
        {
            _logger.LogInformation("[HomeHost] Hardware back — closing menu");
            PostUi(_viewModel.CloseMenu);
            return true;
        }

        if (!_isAuthenticated && _deviceCode != null)
        {
            _logger.LogInformation("[HomeHost] Hardware back during device sign-in — canceling");
            CancelSignIn();
            return true;
        }

        if (HomeFindingStreamsPolicy.HardwareBackShouldCancelFinding(
                _resolveOverlayOpen || _isResolvingStreams || _resolutionStartClaimed || ResolveOverlay.IsVisible))
        {
            _logger.LogInformation("[HomeHost] Hardware back — canceling stream resolution");
            CancelStreamDiscoveryFromUser();
            return true;
        }

        return false;
    }

    private void AndroidBackHandler(global::Android.Views.Keycode keyCode) =>
        TryHandleHardwareBack();

    private void AndroidMenuHandler(global::Android.Views.Keycode keyCode) =>
        PostUi(_viewModel.ToggleMenu);
#endif

    /// <summary>
    /// Back must be consumed (menu close / cancel sign-in / cancel resolution)
    /// instead of exiting the app whenever one of our layers is open. Each
    /// overlay is reported by name so suppression exactly tracks visible
    /// overlays and the Android log can say which one consumed Back.
    /// </summary>
    private void UpdateBackSuppression()
    {
#if ANDROID
        try
        {
            var tracker = MainActivity.OverlaySuppression;
            // Own the Back key for the whole resolution session, not only while
            // progress.IsResolving is true — and while the modal is actually
            // painted (IsVisible), even if a background finally already cleared
            // the ownership flags.
            var streamResolve =
                _resolveOverlayOpen ||
                _isResolvingStreams ||
                _resolutionStartClaimed ||
                ResolveOverlay.IsVisible;
            tracker.Set("stream-resolve", streamResolve);
            tracker.Set("menu", _viewModel.IsMenuOpen);
            tracker.Set("device-code-sign-in", _deviceCode != null);
        }
        catch
        {
        }
#endif
    }

    /// <summary>
    /// Run UI work on the page dispatcher. If we are already on the UI thread,
    /// run inline (a queued Dispatch into WinUI layout is a 0xc000027b trigger).
    /// Fail the update and log; do not throw back into CoreMessaging.
    /// </summary>
    private void PostUi(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        void Run()
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[HomeHost] UI-thread update failed");
            }
        }

        if (Dispatcher.IsDispatchRequired)
        {
            if (!Dispatcher.Dispatch(Run))
            {
                _logger.LogError("[HomeHost] Dispatcher rejected a UI-thread update");
            }

            return;
        }

        Run();
    }
}
