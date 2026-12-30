using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.HomeUi;

/// <summary>
/// Homepage shell: Netflix-style league rows built from the enriched games
/// dictionary, plus the hide/show leagues menu and the adaptive layout state.
/// Platform heads feed it games and viewport changes; it raises
/// <see cref="GamePicked"/> when the user picks a match.
/// </summary>
public sealed partial class HomeViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ILeagueFilterService _leagueFilter;
    private readonly MenuViewModel _menu;
    private readonly IBadgeImageLoader _images;
    private readonly IHomeAssetLocator _assets;
    private readonly UiSoundService _sounds;
    private readonly MatchEventNotificationPolicy _notifications;
    private readonly MatchEventBus _events;
    private readonly SelectionState _selection;
    private readonly ILogger<HomeViewModel> _logger;
    private readonly IVpnProfileInput? _vpnProfileInput;
    private readonly IVpnProfileScanner? _vpnProfileScanner;
    private readonly IVpnProfileLibrary? _vpnProfileLibrary;
    private readonly IVpnServerChoice? _vpnServerChoice;
    private readonly IVpnExitDescriber? _vpnExit;
    private readonly IVpnProfileNamePrompt? _vpnProfileNamePrompt;
    private bool _scanningVpnProfile;
    private readonly IVpnProfileValidator? _vpnProfileValidator;
    private readonly MatchEventDetector _matchEvents = new();
    private readonly object _pendingLock = new();
    /// <summary>
    /// What the user last asked the Use VPN switch to be, while the coordinator works on it.
    /// The switch shows this instead of <see cref="IVpnCoordinator.Enabled"/> until the
    /// request finishes, so it never bounces on→off→on while the tunnel starts.
    /// </summary>
    private bool? _vpnIntent;
    private int _vpnIntentVersion;
    private int _vpnStageStepScheduled;
    private readonly Queue<Action> _pendingUiAssign = new();
    private readonly Queue<Action> _pendingUpdateUi = new();
    private readonly Queue<StagedStrip> _stagedStrips = new();
    private int _imageEpoch;
    private IDictionary<string, List<Game>>? _lastGames;
    private HashSet<string> _lastLiveLeagues = new(StringComparer.OrdinalIgnoreCase);
    private string? _focusedLeague;
    private bool _isMenuOpen;
    private readonly ILocalServiceTrust? _localServiceTrust;
    private readonly ILocalServiceRediscovery? _rediscovery;
    private CancellationTokenSource? _rediscoveryCts;
    private int _rediscoveryRun;
    private string _rediscoveryNote = string.Empty;
    private bool _rediscoveryRunning;
    private string _subtitle = LoadingSubtitle;
    private string _errorMessage = string.Empty;
    private bool _hasGames;
    private bool _isContentLoading = true;
    private Game? _resolvingGame;
    private PendingApply? _pendingApply;
    private string? _pendingLanWarning;
    private string? _pendingServiceError;
    private bool _hasPendingLanWarning;
    private bool _hasPendingServiceError;
    private string _lanWarning = string.Empty;
    private string _serviceError = string.Empty;
    private bool _pendingClearResolving;
    private bool _pendingResetScores;
    private readonly IDesktopUpdateService _updates;
    private readonly ILocalServiceUpdateService _localServiceUpdates;
    private readonly IRemoteComputeController? _remote;
    private readonly IVpnCoordinator? _vpn;
    private string? _vpnProfileNote;
    private readonly IReadOnlySet<string> _leagueAcronyms;
    private DesktopUpdateOffer? _offer;
    private LocalServiceUpdateOffer? _localServiceOffer;
    private LocalServiceUpdateOffer? _localServiceInstall;
    private volatile bool _localServiceInstallFailed;
    private bool _localServiceUpdateBusy;
    private bool _updateBusy;

    /// <summary>
    /// Header subtitle until the first catalog WITH API data lands (the games
    /// feed is a BehaviorSubject seeded with null, so subscribing delivers a
    /// null board immediately — that must read as loading, never "0 games").
    /// Pairs with the spinning crest: only null (pre-API seed / sign-out)
    /// keeps both going; any delivered board — even a legitimately empty one —
    /// is ready.
    /// </summary>
    public const string LoadingSubtitle = "Loading…";

    private sealed record PendingApply(
        IReadOnlyList<LeagueRowModel> Rows,
        IReadOnlyList<Game> Display,
        IDictionary<string, List<Game>>? Dict);

    /// <summary>Cards a new row still owes its strip (staged materialization).</summary>
    private sealed class StagedStrip
    {
        public required LeagueRowViewModel Row { get; init; }
        public required IReadOnlyList<Game> Games { get; init; }
        public required int Epoch { get; init; }
        public int Next { get; set; }
    }

    public HomeViewModel(
        ILeagueFilterService leagueFilter,
        MenuViewModel menu,
        IBadgeImageLoader images,
        IHomeAssetLocator assets,
        UiSoundService sounds,
        MatchEventNotificationPolicy notifications,
        MatchEventBus events,
        SelectionState selection,
        ILogger<HomeViewModel> logger,
        IDesktopUpdateService updates,
        ILocalServiceUpdateService? localServiceUpdates = null,
        IRemoteComputeController? remoteCompute = null,
        Microsoft.Extensions.Options.IOptions<GamesApiSettings>? gamesApi = null,
        IVpnCoordinator? vpn = null,
        ILocalServiceTrust? localServiceTrust = null,
        ILocalServiceRediscovery? rediscovery = null,
        IVpnProfileInput? vpnProfileInput = null,
        IVpnProfileValidator? vpnProfileValidator = null,
        TimeProvider? time = null,
        IVpnProfileScanner? vpnProfileScanner = null,
        IVpnProfileLibrary? vpnProfileLibrary = null,
        IVpnProfileNamePrompt? vpnProfileNamePrompt = null,
        PresenceSession? presence = null,
        INicknameService? nicknames = null,
        IPresenceRuntime? presenceRuntime = null,
        IVpnServerChoice? vpnServerChoice = null,
        IVpnExitDescriber? vpnExit = null)
    {
        _vpnServerChoice = vpnServerChoice;
        _vpnExit = vpnExit;
        if (_vpnServerChoice is not null)
        {
            _vpnServerChoice.Changed += OnVpnServerChanged;
        }

        if (_vpnExit is not null)
        {
            _vpnExit.Updated += OnVpnServerChanged;
        }

        _vpnProfileScanner = vpnProfileScanner;
        _vpnProfileLibrary = vpnProfileLibrary;
        _vpnProfileNamePrompt = vpnProfileNamePrompt;
        _presence = presence;
        _nicknames = nicknames;
        _exitRetry = new VpnExitRetry(time ?? TimeProvider.System);
        _vpnProfileInput = vpnProfileInput;
        _vpnProfileValidator = vpnProfileValidator;
        _localServiceTrust = localServiceTrust;
        _rediscovery = rediscovery;
        _leagueFilter = leagueFilter ?? throw new ArgumentNullException(nameof(leagueFilter));
        _menu = menu ?? throw new ArgumentNullException(nameof(menu));
        _images = images ?? throw new ArgumentNullException(nameof(images));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _sounds = sounds ?? throw new ArgumentNullException(nameof(sounds));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _updates = updates ?? throw new ArgumentNullException(nameof(updates));
        _localServiceUpdates = localServiceUpdates ?? new NullLocalServiceUpdateService();
        _remote = remoteCompute;
        _vpn = vpn;
        _leagueAcronyms = LeagueDisplayName.AcronymSet(gamesApi?.Value?.LeagueAcronyms);
        if (_remote is not null)
        {
            _remote.Changed += OnRemoteComputeChanged;
        }

        if (_vpn is not null)
        {
            _vpn.Changed += OnVpnChanged;
            _vpn.ProfileRequested += OnVpnProfileRequested;
            // The coordinator is started once by the head at startup (MauiProgram /
            // Linux App); a view model only consumes it.
        }

        Layout.PropertyChanged += OnLayoutPropertyChanged;

        Toast = new MatchEventToastViewModel(Layout);

        _leagueFilter.Changed += OnFilterChanged;
        _updates.OfferChanged += OnUpdateOfferChanged;
        _updates.ApplyFailed += OnUpdateApplyFailed;
        _updates.Start();
        _localServiceUpdates.OfferChanged += OnLocalServiceUpdateOfferChanged;
        _localServiceUpdates.ApplyFailed += OnLocalServiceUpdateApplyFailed;
        _localServiceUpdates.StageChanged += OnLocalServiceUpdateStageChanged;
        _localServiceUpdates.Start();
        StartPresence(presenceRuntime);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the UI thread when the user picks a match.</summary>
    public event Action<Game>? GamePicked;

    private readonly VpnExitRetry _exitRetry;

    /// <summary>
    /// Heads call this with every delivered search outcome. A search refused only because the VPN exit was not up yet
    /// is picked again by itself when the exit connects (<see cref="VpnExitRetry"/>). Safe from any thread.
    /// </summary>
    public void NoteSearchOutcome(Game game, StreamResolutionOutcome outcome)
    {
        if (_vpn is not null)
        {
            _exitRetry.Arm(game, outcome, _vpn.ConnectionState);
        }
    }

    private void SearchAgainIfTheExitConnected()
    {
        if (_vpn is null || _resolvingGame is not null
            || _exitRetry.TakeWhenExitConnects(_vpn.ConnectionState, _vpn.WantsVpn) is not { } game)
        {
            return;
        }

        _logger.LogInformation("VPN exit connected: searching again for the game that was waiting for it");
        // A game that has left the board (finished, or its league hidden) is not opened.
        var card = EnumerateCards().FirstOrDefault(c => HomePlaybackIntent.SameGame(c.Game, game));
        if (card is not null)
        {
            OnCardPicked(card);
        }
    }

    /// <summary>Raised when the user taps "Sign out" in the settings menu (head-handled).</summary>
    public event Action? SignOutRequested;

    /// <summary>Raised on the UI thread after rows are rebuilt, with the visible game count.</summary>
    public event Action<int>? GamesUpdated;

    /// <summary>
    /// Raised when catalog/error/image work is queued from any thread.
    /// <see cref="Views.HomeView"/> starts the UI apply pump from this.
    /// </summary>
    public event Action? WorkQueued;

    /// <summary>
    /// Gets a value that indicates whether the UI-thread apply pump still has
    /// catalog, error, or image work to drain.
    /// </summary>
    public bool HasPendingWork
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingApply != null
                    || _hasPendingLanWarning
                    || _hasPendingServiceError
                    || _pendingClearResolving
                    || _pendingResetScores
                    || _pendingRoster
                    || _pendingUiAssign.Count > 0
                    || _pendingUpdateUi.Count > 0;
            }
        }
    }

    public HomeLayoutState Layout { get; } = new();

    /// <summary>The homepage match-event toast (queue/dismiss state machine).</summary>
    public MatchEventToastViewModel Toast { get; }

    public ObservableCollection<LeagueRowViewModel> Rows { get; } = new();

    public ObservableCollection<LeagueToggleViewModel> LeagueToggles { get; } = new();

    public int GameCount { get; private set; }

    public bool IsMenuOpen
    {
        get => _isMenuOpen;
        set
        {
            if (_isMenuOpen == value) return;
            _isMenuOpen = value;
            Raise(nameof(IsMenuOpen));
        }
    }

    public string Subtitle
    {
        get => _subtitle;
        private set
        {
            if (_subtitle == value) return;
            _subtitle = value;
            Raise(nameof(Subtitle));
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (_errorMessage == value) return;
            _errorMessage = value;
            Raise(nameof(ErrorMessage));
            Raise(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public bool HasGames
    {
        get => _hasGames;
        private set
        {
            if (_hasGames == value) return;
            _hasGames = value;
            Raise(nameof(HasGames));
            Raise(nameof(ShowEmptyState));
        }
    }

    /// <summary>
    /// Empty copy only after a board WITH API data has arrived (all leagues
    /// filtered out by the user). Null and empty boards are still loading —
    /// the enriched-first service never delivers an empty initial board as a
    /// settled state.
    /// </summary>
    public bool ShowEmptyState => !_hasGames && !_isContentLoading;

    /// <summary>
    /// Keep the rows host hidden until the enriched-first service publishes
    /// (BBC done or valve). Painting cards while <see cref="IsContentLoading"/>
    /// is true showed scoreless games that then reshuffled, and left the TV
    /// scroller mid-board. Desktop/Windows bind the same property — rows stay
    /// empty until the first board anyway, so the gate is effectively a no-op.
    /// </summary>
    public bool ShowGameRows => !_isContentLoading;

    /// <summary>
    /// True until a games dictionary WITH API data lands (and again after a
    /// sign-out clears the feed). This is the crest's spin signal: it reflects
    /// actual catalog readiness, never a timer — only null applies (pre-API
    /// seed / sign-out) keep it loading; a delivered board, empty included,
    /// is ready.
    /// </summary>
    public bool IsContentLoading
    {
        get => _isContentLoading;
        private set
        {
            if (_isContentLoading == value) return;
            _isContentLoading = value;
            Raise(nameof(IsContentLoading));
            Raise(nameof(ShowEmptyState));
            Raise(nameof(ShowGameRows));
        }
    }

    /// <summary>Feed the latest games dictionary. Safe to call from any thread.</summary>
    public void UpdateGames(IDictionary<string, List<Game>>? gamesByLeague)
    {
        // Sign-out and an expired session empty the board; nothing may then open by itself.
        if (gamesByLeague is null || gamesByLeague.Count == 0)
        {
            _exitRetry.Disarm();
        }

        _lastGames = gamesByLeague;
        Rebuild();
    }

    /// <summary>Local-service discovery warning. Catalog success must not clear this.</summary>
    public void SetLanWarning(string? message)
    {
        lock (_pendingLock)
        {
            _pendingLanWarning = message ?? string.Empty;
            _hasPendingLanWarning = true;
        }

        NotifyWorkQueued();
    }

    /// <summary>Catalog / playback / update error. Null clears only this channel.</summary>
    public void SetServiceError(string? message)
    {
        lock (_pendingLock)
        {
            _pendingServiceError = message ?? string.Empty;
            _hasPendingServiceError = true;
        }

        NotifyWorkQueued();
    }

    /// <summary>Playback/update errors share the service-error channel.</summary>
    public void SetError(string? message) => SetServiceError(message);

    /// <summary>Sign-out / full reset.</summary>
    public void ClearErrors()
    {
        SetLanWarning(null);
        SetServiceError(null);
    }

    /// <summary>Reclassify the layout for a new viewport size / idiom.</summary>
    public void SetViewport(double width, double height, bool isTelevision) =>
        Layout.Apply(HomeLayoutClassifier.Classify(width, height, isTelevision));

    public void ToggleMenu()
    {
        var opening = !IsMenuOpen;
        IsMenuOpen = opening;
        if (opening)
        {
            RefreshNickname();
            RefreshLeagueToggles();
            RaiseLocalServiceTrust();
        }

        _sounds.Play(opening ? UiSound.MenuOpen : UiSound.Back);
    }

    public void CloseMenu()
    {
        if (!IsMenuOpen) return;
        IsMenuOpen = false;
        _sounds.Play(UiSound.Back);
    }

    public void ShowAllLeagues() => _menu.ShowAllLeagues();

    public void ResetLeaguesToDefaults() => _menu.ResetToDefaults();

    /// <summary>Settings: the persisted "UI sounds" switch (default ON).</summary>
    public bool UiSoundsEnabled
    {
        get => _menu.UiSoundsEnabled;
        set
        {
            if (_menu.UiSoundsEnabled == value) return;
            _menu.ToggleUiSounds();
            Raise(nameof(UiSoundsEnabled));
        }
    }

    /// <summary>
    /// Settings: the persisted "Goal notifications" switch (default ON).
    /// OFF suppresses the sting, the toast AND the card flash; the separate
    /// "UI sounds" switch still gates the sting's audio when this is ON.
    /// </summary>
    public bool GoalNotificationsEnabled
    {
        get => _menu.GoalNotificationsEnabled;
        set
        {
            if (_menu.GoalNotificationsEnabled == value) return;
            _menu.ToggleGoalNotifications();
            Raise(nameof(GoalNotificationsEnabled));
        }
    }

    /// <summary>
    /// Settings: the "Use VPN" switch. Turning it on from a device that can
    /// supply a profile starts that device's tunnel (the coordinator asks for a
    /// profile first if it has none). From a device that cannot supply, such as
    /// Android TV, it probes the local-service and adopts the exit another
    /// device runs, or shows why there is none. The switch shows the saved choice
    /// (<see cref="IVpnCoordinator.WantsVpn"/>), so it stays on while no exit is up (the chip says not connected). Turning it off is per-Client: only the exit owner
    /// disables the shared exit; any other device just detaches its own route
    /// and persists "off" (which also flips the DoH row back on immediately
    /// via <see cref="DnsOverHttpsAvailable"/>).
    /// </summary>
    public bool UseVpnEnabled
    {
        get => _vpnIntent ?? _vpn?.WantsVpn ?? false;
        set
        {
            var vpn = _vpn;
            if (vpn is null || UseVpnEnabled == value)
            {
                return;
            }

            // The switch follows the user at once and holds that until the coordinator has
            // finished; then it shows the saved choice.
            _vpnIntent = value;
            var version = Interlocked.Increment(ref _vpnIntentVersion);
            Raise(nameof(UseVpnEnabled));
            Raise(nameof(ShowVpnDiagnostics));
            RaiseVpnIndicator();
            _ = ObserveVpnAsync(async () =>
            {
                try
                {
                    await vpn.SetEnabledAsync(value).ConfigureAwait(false);
                }
                finally
                {
                    lock (_pendingLock)
                    {
                        _pendingUpdateUi.Enqueue(() =>
                        {
                            if (Volatile.Read(ref _vpnIntentVersion) == version)
                            {
                                _vpnIntent = null;
                            }
                        });
                    }

                    OnVpnChanged();
                }
            });
        }
    }

    /// <summary>Paces the chip through each WireGuard stage. Replaceable so tests can drive the clock.</summary>
    public VpnStageDisplay VpnStageDisplay { get; set; } = new();

    public bool CanSupplyVpn => _vpn?.CanSupply ?? false;

    /// <summary>
    /// Whether the user may be asked for a WireGuard file. A head that cannot
    /// take a file (Android TV) supplies from the local-service profile
    /// instead, so this never shows a picker there even though the TV can
    /// supply the tunnel.
    /// </summary>
    public bool ShowVpnProfilePicker => CanSupplyVpn && !Layout.IsTv;

    /// <summary>Scanning is offered only beside the file choice, and only with a camera.</summary>
    public bool ShowVpnQrScanner => ShowVpnProfilePicker && _vpnProfileScanner?.CanScan == true;

    public const string SavedProfilesUnreadable = "Your saved profiles could not be read.";
    public const string RemoveInUseRefused = "Turn Use VPN off before removing the profile in use.";

    /// <summary>Saved profiles by name; their contents never reach the view.</summary>
    public IReadOnlyList<SavedVpnProfile> SavedVpnProfiles { get; private set; } = [];

    public bool ShowSavedVpnProfiles => ShowVpnProfilePicker && SavedVpnProfiles.Count > 0;

    public bool ShowVpn => _vpn is not null;

    /// <summary>
    /// Manual hop diagnostics only while Use VPN is on. Hidden when the
    /// switch is off so TV D-pad does not land on a no-op (self-test already
    /// runs automatically on CONNECT / VPN failures).
    /// </summary>
    public bool ShowVpnDiagnostics => ShowVpn && UseVpnEnabled;

    public string VpnStatus => _vpnProfileNote ?? _vpn?.Status ?? "";

    /// <summary>
    /// The chosen file could not be read. The status line does not include the file.
    /// </summary>
    public void NoteVpnProfileUnreadable() =>
        NoteVpnProfileProblem("The WireGuard profile could not be read.");

    /// <summary>
    /// Shows why a profile was not used. The text must never contain profile content
    /// (the validator reasons name the missing field, never a key).
    /// </summary>
    public void NoteVpnProfileProblem(string problem)
    {
        _vpnProfileNote = problem;
        Raise(nameof(VpnStatus));
        Raise(nameof(HasVpnStatus));
    }

    /// <summary>
    /// Menu: asks the head's chooser (file picker, or file-or-paste dialog) for a profile,
    /// checks it, and only then supplies it. Every outcome that is not a supply says why
    /// in <see cref="VpnStatus"/>; nothing is swallowed and the profile is never logged.
    /// </summary>
    public async Task ChooseVpnProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_vpnProfileInput is null)
        {
            NoteVpnProfileProblem("Choosing a WireGuard profile is not available on this device.");
            return;
        }

        await SupplyRequestedProfileAsync(_vpnProfileInput.RequestAsync, cancellationToken);
    }

    /// <summary>Menu: scans a profile QR code with the camera, then the same checks as a chosen file.</summary>
    public async Task ScanVpnProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_vpnProfileScanner is not { CanScan: true })
        {
            NoteVpnProfileProblem("Scanning a QR code is not available on this device.");
            return;
        }

        // A second tap while the camera is opening must not stack a second camera.
        if (_scanningVpnProfile)
        {
            return;
        }

        _scanningVpnProfile = true;
        try
        {
            await SupplyRequestedProfileAsync(_vpnProfileScanner.ScanAsync, cancellationToken);
        }
        finally
        {
            _scanningVpnProfile = false;
        }
    }

    private async Task SupplyRequestedProfileAsync(
        Func<CancellationToken, Task<VpnProfileInputResult>> request,
        CancellationToken cancellationToken)
    {
        if (_vpnProfileValidator is null)
        {
            // Never send text nobody checked: a head without a validator refuses, visibly.
            NoteVpnProfileProblem("Checking a WireGuard profile is not available on this device.");
            return;
        }

        VpnProfileInputResult result;
        try
        {
            result = await request(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("VPN profile chooser failed ({ExceptionType})", ex.GetType().Name);
            NoteVpnProfileProblem("The WireGuard profile chooser failed unexpectedly.");
            return;
        }

        switch (result.Kind)
        {
            case VpnProfileInputKind.Cancelled:
                return;
            case VpnProfileInputKind.Failed:
                NoteVpnProfileProblem(string.IsNullOrWhiteSpace(result.Error)
                    ? "The WireGuard profile chooser failed."
                    : result.Error);
                return;
        }

        var conf = result.Conf;
        var reason = _vpnProfileValidator!.Validate(conf);
        if (reason is not null)
        {
            _logger.LogInformation("VPN profile rejected before supplying: {Reason}", reason);
            NoteVpnProfileProblem(reason + ".");
            return;
        }

        _logger.LogInformation("VPN profile accepted ({Length} chars)", conf!.Length);

        // Saved first, so it stays on the list even if this exit will not come up.
        var saved = true;
        if (_vpnProfileLibrary is not null)
        {
            try
            {
                await _vpnProfileLibrary.AddAsync(conf, result.FileName, _vpnProfileNamePrompt, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Saving the VPN profile to the list failed ({ExceptionType})", ex.GetType().Name);
                saved = false;
            }
        }

        await ApplyHandPickedVpnProfileAsync(conf);
        await RefreshSavedVpnProfilesAsync();
        if (!saved)
        {
            NoteVpnProfileProblem("The profile is in use but could not be added to your saved profiles.");
        }
    }

    private async Task ApplyVpnProfileAsync(string conf)
    {
        try
        {
            await SupplyVpnProfileAsync(conf);
        }
        catch (OperationCanceledException)
        {
            // The app is going away or the request was cancelled: nothing to explain.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Supplying the VPN profile failed ({ExceptionType})", ex.GetType().Name);
            NoteVpnProfileProblem("The WireGuard profile could not be applied.");
        }
    }

    /// <summary>Reads the saved profiles again (and, after an upgrade, carries the current one in).</summary>
    public async Task RefreshSavedVpnProfilesAsync()
    {
        // A television has no profile list to show or remove from, so it never keeps a second
        // copy of the key.
        if (_vpnProfileLibrary is null || Layout.IsTv)
        {
            return;
        }

        try
        {
            SavedVpnProfiles = await _vpnProfileLibrary.ListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Reading the saved VPN profiles failed ({ExceptionType})", ex.GetType().Name);
            NoteVpnProfileProblem(SavedProfilesUnreadable);
            return;
        }

        Raise(nameof(SavedVpnProfiles));
        Raise(nameof(ShowSavedVpnProfiles));
    }

    /// <summary>Menu: makes a saved profile the active one.</summary>
    public async Task UseSavedVpnProfileAsync(string id)
    {
        if (_vpnProfileLibrary is null)
        {
            return;
        }

        string? conf;
        SavedVpnProfile? inUse;
        try
        {
            // Read again: the tunnel may have moved to another server since the menu drew the list.
            inUse = (await _vpnProfileLibrary.ListAsync()).FirstOrDefault(p => p.Id == id && p.InUse);

            // Already the one in use: picking it again would only restart the tunnel.
            if (UseVpnEnabled && inUse is { OnRecommendedServer: false })
            {
                return;
            }

            conf = await _vpnProfileLibrary.GetAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Reading a saved VPN profile failed ({ExceptionType})", ex.GetType().Name);
            NoteVpnProfileProblem(SavedProfilesUnreadable);
            return;
        }

        if (conf is null)
        {
            await RefreshSavedVpnProfilesAsync();
            return;
        }

        // Use VPN off and the profile already in use: the viewer only turns it on, replacing nothing.
        if (!UseVpnEnabled && inUse is not null)
        {
            await ApplyVpnProfileAsync(conf);
        }
        else
        {
            await ApplyHandPickedVpnProfileAsync(conf);
        }

        await RefreshSavedVpnProfilesAsync();
    }

    /// <summary>Menu: forgets a saved profile. The one the VPN is using stays until Use VPN is off.</summary>
    public async Task RemoveSavedVpnProfileAsync(string id)
    {
        if (_vpnProfileLibrary is null)
        {
            return;
        }

        try
        {
            // Read again: a pick may still be applying since the menu last drew the list.
            var inUse = (await _vpnProfileLibrary.ListAsync()).Any(p => p.Id == id && p.InUse);
            if (inUse && UseVpnEnabled)
            {
                NoteVpnProfileProblem(RemoveInUseRefused);
                return;
            }

            if (inUse && _vpn is not null)
            {
                foreach (var conf in await _vpnProfileLibrary.GetAllFormsAsync(id))
                {
                    await _vpn.ForgetProfileAsync(conf);
                }
            }

            await _vpnProfileLibrary.RemoveAsync(id);

            // The hand pick was of the profile in use: without it there is nothing to hold.
            if (inUse && _vpnServerChoice?.PickedByHand == true)
            {
                await _vpnServerChoice.ChooseAutomaticAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Removing a saved VPN profile failed ({ExceptionType})", ex.GetType().Name);
            NoteVpnProfileProblem("That profile could not be removed.");
            return;
        }

        await RefreshSavedVpnProfilesAsync();
    }

    public bool HasVpnStatus => VpnStatus.Length > 0;

    /// <summary>Menu: the server the VPN uses, and whether the viewer's own pick is holding it.</summary>
    public string VpnServerText
    {
        get
        {
            if (!UseVpnEnabled || _vpnExit?.Current?.ExitLabel is not { } server)
            {
                return "";
            }

            return "VPN server: " + server
                + (_vpnServerChoice?.PickedByHand == true && _vpn?.UsesRemoteExit != true ? " (picked by hand)" : "");
        }
    }

    public bool ShowVpnServer => VpnServerText.Length > 0;

    /// <summary>Menu: the recommended server that is held back, and why (Client#457).</summary>
    public string VpnServerWaitingText => UseVpnEnabled ? _vpnServerChoice?.Waiting ?? "" : "";

    public bool ShowVpnServerWaiting => VpnServerWaitingText.Length > 0;

    public bool ShowAutomaticVpnServer => ShowVpnProfilePicker && _vpnServerChoice?.PickedByHand == true;

    /// <summary>Menu: go back to following the best server.</summary>
    public Task UseAutomaticVpnServerAsync() => _vpnServerChoice?.ChooseAutomaticAsync() ?? Task.CompletedTask;

    private void OnVpnServerChanged()
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(RaiseVpnServer);
        }

        NotifyWorkQueued();
    }

    private void RaiseVpnServer()
    {
        Raise(nameof(VpnServerText));
        Raise(nameof(ShowVpnServer));
        Raise(nameof(VpnServerWaitingText));
        Raise(nameof(ShowVpnServerWaiting));
        Raise(nameof(ShowAutomaticVpnServer));
    }

    /// <summary>Applies a profile the viewer chose; it is kept by hand only when it took.</summary>
    private async Task ApplyHandPickedVpnProfileAsync(string conf)
    {
        if (_vpnServerChoice is null)
        {
            await ApplyVpnProfileAsync(conf);
            return;
        }

        try
        {
            await _vpnServerChoice.SupplyHandPickedAsync(conf, () => ApplyVpnProfileAsync(conf));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Recording the hand-picked VPN profile failed ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// The homepage VPN chip. Driven by the coordinator's
    /// <see cref="IVpnCoordinator.ConnectionState"/>, never by the "Use VPN"
    /// switch (<see cref="UseVpnEnabled"/>), so it reads connected only while a
    /// real tunnel or exit carries traffic. See <see cref="VpnIndicator"/>.
    /// </summary>
    public VpnIndicator VpnIndicatorState
    {
        get
        {
            var vpn = _vpn;
            if (vpn is null)
            {
                return VpnIndicator.From(VpnConnectionState.Off);
            }

            var state = vpn.ConnectionState;
            var phase = vpn.PhaseStatus;

            if (state == VpnConnectionState.Off && !UseVpnEnabled)
            {
                // Use VPN is off: the chip is off (and hidden), whatever a tunnel is doing.
                phase = new VpnPhaseStatus(VpnPhase.Off);
            }
            else if (_vpnIntent == true && state == VpnConnectionState.Off)
            {
                // Switched on, coordinator still starting: not connected, at the stage it reached.
                state = VpnConnectionState.Reconnecting;
                if (phase.Phase is VpnPhase.Off or VpnPhase.Connected)
                {
                    phase = new VpnPhaseStatus(VpnPhase.LoadingConfig);
                }
            }

            var chip = VpnStageDisplay.Update(state, phase).WithSharedClients(vpn.ExitClientCount);
            // Client#457: after the update, so no stage step of the failed start stays queued.
            if (!UseVpnEnabled && vpn.StartFailed)
            {
                return VpnIndicator.StartFailed;
            }

            // Another device is the exit: the stage says so while coming up, the coordinator says so once connected.
            return chip.WithRemoteExit(chip.UsesRemoteExit || vpn.UsesRemoteExit);
        }
    }

    /// <summary>
    /// The chip is drawn only while Use VPN is on (the coordinator is
    /// committed: a tunnel is supplying or an exit is adopted). While off —
    /// or when the probe found no exit and the switch snapped back — the
    /// header shows no chip at all; the status row still explains why. The exception is a VPN
    /// that turns itself on and could not start (Client#457): the chip says it is off.
    /// </summary>
    public bool ShowVpnIndicator => _vpn is not null && (UseVpnEnabled || _vpn.StartFailed);

    public string VpnIndicatorGlyph => VpnIndicatorState.Glyph;

    /// <summary>The short chip label (18 characters or fewer). The long wording is <see cref="VpnIndicatorLongText"/>.</summary>
    public string VpnIndicatorText => VpnIndicatorState.Text;

    /// <summary>Accessibility / tooltip wording for the chip; the header never draws it.</summary>
    public string VpnIndicatorLongText => VpnIndicatorState.LongText;

    /// <summary>Another device is the VPN exit: the chip shows a remote-exit icon (never the device name).</summary>
    public bool VpnIndicatorUsesRemoteExit => VpnIndicatorState.UsesRemoteExit;

    public bool VpnIndicatorIsConnected => VpnIndicatorState.IsConnected;

    public bool VpnIndicatorIsNotConnected => VpnIndicatorState.IsNotConnected;

    /// <summary>The settings view opens a configuration picker.</summary>
    public event Action? VpnProfileRequested;

    public Task SupplyVpnProfileAsync(string conf)
    {
        _vpnProfileNote = null;
        return _vpn?.SupplyProfileAsync(conf) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Menu: run hop diagnostics and paint the result onto
    /// <see cref="VpnStatus"/> (including CONNECT failures HTTP retried past).
    /// </summary>
    /// <summary>
    /// Menu: shown once this device has learned a local-service certificate, or refused one.
    /// The pin only changes through <see cref="ResetLocalServiceTrustAsync"/>.
    /// </summary>
    public bool ShowLocalServiceTrust =>
        _localServiceTrust is { } trust
        && (trust.IsPinned || trust.LastRefusal is not null || LocalServiceRediscoveryNote.Length > 0);

    /// <summary>The Reset button is shown only while a pin exists, so a stale refusal cannot invite a needless reset.</summary>
    public bool ShowLocalServiceTrustReset => _localServiceTrust is { IsPinned: true };

    public string LocalServiceTrustNote =>
        _localServiceTrust is not { } trust
            ? ""
            : LocalServiceRediscoveryNote.Length > 0
                ? LocalServiceRediscoveryNote
                : trust.LastRefusal
                ?? (trust.IsPinned
                    ? "This device only talks to the local-service it first connected to over HTTPS."
                    : "");

    public const string LocalServiceSearchingNote = "Looking for local-service…";
    public const string LocalServiceNotFoundNote = "No local-service found yet.";

    /// <summary>
    /// Progress after a reset: "Looking for…" while discovery runs, "No local-service found yet."
    /// if it gave up and nothing is pinned, empty once one answered.
    /// </summary>
    private string LocalServiceRediscoveryNote =>
        _rediscoveryRunning || _localServiceTrust is { IsPinned: false } ? _rediscoveryNote : string.Empty;

    public const string ResetLocalServiceTrustPrompt =
        "The next local-service this device finds will be trusted. Only do this after reinstalling it.";

    /// <summary>
    /// Confirmation for <see cref="ResetLocalServiceTrustAsync"/>. The view plugs in a
    /// dialog; tests plug in a function. A missing or cancelling confirmation leaves the pin.
    /// </summary>
    public Func<string, Task<bool>>? ConfirmLocalServiceTrustReset { get; set; }

    /// <summary>
    /// Menu: forget the trusted local-service certificate after confirmation. The next
    /// HTTPS contact is trusted afresh, so use it after reinstalling the local-service,
    /// not while an unknown device is on the network.
    /// </summary>
    public async Task ResetLocalServiceTrustAsync()
    {
        if (_localServiceTrust is null)
        {
            return;
        }

        var confirm = ConfirmLocalServiceTrustReset;
        if (confirm is null || !await confirm(ResetLocalServiceTrustPrompt).ConfigureAwait(true))
        {
            return;
        }

        _localServiceTrust.Reset();
        _rediscoveryNote = string.Empty;
        RaiseLocalServiceTrust();
        await RediscoverLocalServiceAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// After a confirmed reset, look for the local-service now instead of on the next stream
    /// request. Awaiting this never blocks the UI thread (discovery is async). Discovery is the
    /// normal endpoint policy, so it also trusts on first use: the first local-service that
    /// answers is pinned here, during the search, rather than at the next stream request
    /// (what the confirmation prompt says will happen). A second Reset while a search runs
    /// cancels that search and starts a fresh one; the older run then ends without touching
    /// the note.
    /// </summary>
    private async Task RediscoverLocalServiceAsync()
    {
        if (_rediscovery is null)
        {
            return;
        }

        var run = Interlocked.Increment(ref _rediscoveryRun);
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _rediscoveryCts, cts);
        if (previous is not null)
        {
            // The older search is superseded: cancel it and let go of its source.
            try { previous.Cancel(); } finally { previous.Dispose(); }
        }

        _rediscoveryRunning = true;
        _rediscoveryNote = LocalServiceSearchingNote;
        RaiseLocalServiceTrust();

        var found = false;
        try
        {
            found = await _rediscovery.RediscoverAsync(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer Reset (it owns the note) or closed while looking: say nothing,
            // but never leave the "Looking for…" state behind for the run that is still current.
            if (run == Volatile.Read(ref _rediscoveryRun))
            {
                _rediscoveryRunning = false;
                _rediscoveryNote = string.Empty;
            }

            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HomeViewModel] Local-service rediscovery after a trust reset failed");
        }

        if (run != Volatile.Read(ref _rediscoveryRun))
        {
            return;
        }

        _rediscoveryRunning = false;
        _rediscoveryNote = found ? string.Empty : LocalServiceNotFoundNote;
        RaiseLocalServiceTrust();
    }

    private void RaiseLocalServiceTrust()
    {
        Raise(nameof(ShowLocalServiceTrust));
        Raise(nameof(ShowLocalServiceTrustReset));
        Raise(nameof(LocalServiceTrustNote));
    }

    public Task RunVpnDiagnosticsAsync()
    {
        _vpnProfileNote = null;
        return _vpn?.RunDiagnosticsAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// Whether the DoH toggle applies right now. With VPN on, no hostname is
    /// ever resolved by DoH (internet names go through the tunnel's DNS;
    /// local names go straight to system DNS), so the control is disabled.
    /// The stored preference is left untouched and reapplies when VPN is off.
    /// </summary>
    public bool DnsOverHttpsAvailable => _vpn is null || !_vpn.Enabled;

    /// <summary>
    /// Visual weight for the DoH row. While VPN is on the row is dimmed but
    /// stays focusable: onto TV, disabling it would rip it out of the D-pad
    /// focus chain, making it unreachable and blocking the drawer scroll.
    /// </summary>
    public double DnsOverHttpsOpacity => DnsOverHttpsAvailable ? 1.0 : 0.45;

    public string DnsOverHttpsNote => DnsOverHttpsAvailable
        ? "Asks a DoH resolver for internet names; falls back to system DNS."
        : "Not used while VPN is on (tunnel DNS for internet names).";

    /// <summary>
    /// Settings: DNS over HTTPS (default ON). Prefer the DoH resolver for
    /// internet lookups; fall back to system DNS if DoH misses. Never used
    /// for LAN names (they go straight to system DNS) or while VPN is on
    /// (internet names resolve in the tunnel). While VPN is on, the switch is
    /// dimmed (<see cref="DnsOverHttpsAvailable"/>), shows OFF, and ignores
    /// toggles; the stored preference itself is untouched and reapplies as
    /// soon as VPN turns off.
    /// </summary>
    public bool DnsOverHttpsFallbackEnabled
    {
        get => DnsOverHttpsAvailable && _menu.DnsOverHttpsFallbackEnabled;
        set
        {
            if (!DnsOverHttpsAvailable)
            {
                Raise(nameof(DnsOverHttpsFallbackEnabled));
                return;
            }

            if (_menu.DnsOverHttpsFallbackEnabled == value) return;
            _menu.ToggleDnsOverHttpsFallback();
            Raise(nameof(DnsOverHttpsFallbackEnabled));
        }
    }

    /// <summary>Settings: share anonymous stream/scrape health (opt-in, default off).</summary>
    public bool StreamHealthDataCollectionEnabled
    {
        get => _menu.StreamHealthDataCollectionEnabled;
        set
        {
            if (_menu.StreamHealthDataCollectionEnabled == value) return;
            _menu.ToggleStreamHealthDataCollection();
            Raise(nameof(StreamHealthDataCollectionEnabled));
        }
    }

    private string _remoteGuestCode = "";
    private bool _useOtherLocalService;
    private bool _localServiceFound;

    public bool ShareComputeEnabled
    {
        get => _remote?.ShareEnabled ?? false;
        set
        {
            if (_remote is null || _remote.ShareEnabled == value)
            {
                return;
            }

            if (value && (!_localServiceFound || UseOtherLocalService))
            {
                return;
            }

            _ = ObserveRemoteAsync(() => _remote.SetShareEnabledAsync(value));
        }
    }

    /// <summary>
    /// A host-share-capable local-service was found on this LAN. Share stays
    /// off until then; an already-on switch stays usable so sharing can be
    /// turned off.
    /// </summary>
    public bool CanShareLocalService =>
        ShowHostCompute && (_localServiceFound || ShareComputeEnabled);

    public bool ShowShareNeedLocalService =>
        ShowHostCompute && !_localServiceFound && !ShareComputeEnabled;

    /// <summary>Host-share-capable LAN result. Safe to call from any thread.</summary>
    public void SetLocalServiceFound(bool found)
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() =>
            {
                if (_localServiceFound == found)
                {
                    return;
                }

                _localServiceFound = found;
                RaiseLocalServiceUpdateUi();
                Raise(nameof(CanShareLocalService));
                Raise(nameof(ShowShareNeedLocalService));
            });
        }

        NotifyWorkQueued();
    }

    public string RemoteInviteCode => _remote?.InviteCode ?? "";

    public bool HasRemoteInvite => RemoteInviteCode.Length > 0;

    private bool CanUseRemoteCompute =>
        _remote?.HasRelayUser == true && _remote.OffersRemoteCompute;

    /// <summary>Share switch. Hidden while using another user's local-service, without relay-user, or on a 404.</summary>
    public bool ShowHostCompute => CanUseRemoteCompute && !UseOtherLocalService;

    /// <summary>The other-user switch. Hidden while this computer is sharing.</summary>
    public bool ShowGuestCompute => CanUseRemoteCompute && _remote?.ShareEnabled != true;

    /// <summary>
    /// On only while this device is using another user's local-service.
    /// Off is neither: both choices stay available and neither is engaged.
    /// </summary>
    public bool UseOtherLocalService
    {
        get => _useOtherLocalService || _remote?.IsGuestPaired == true;
        set
        {
            if (value == UseOtherLocalService)
            {
                return;
            }

            if (!value)
            {
                _useOtherLocalService = false;
                if (_remote?.IsGuestPaired != true)
                {
                    Raise(nameof(UseOtherLocalService));
                    Raise(nameof(ShowHostCompute));
                    Raise(nameof(ShowGuestEntry));
                    Raise(nameof(CanShareLocalService));
                    Raise(nameof(ShowShareNeedLocalService));
                }

                _ = ObserveRemoteAsync(() => _remote?.StopUsingRemoteAsync() ?? Task.CompletedTask);
                return;
            }

            _useOtherLocalService = true;
            Raise(nameof(UseOtherLocalService));
            Raise(nameof(ShowHostCompute));
            Raise(nameof(ShowGuestEntry));
            Raise(nameof(CanShareLocalService));
            Raise(nameof(ShowShareNeedLocalService));
        }
    }

    public bool ShowGuestEntry =>
        ShowGuestCompute && UseOtherLocalService && _remote?.IsGuestPaired != true;

    public void RefreshRemoteComputeAccess() =>
        _ = ObserveRemoteAsync(() => _remote?.RefreshAccessAsync() ?? Task.CompletedTask);

    public string RemoteGuestCode
    {
        get => _remoteGuestCode;
        set
        {
            if (_remoteGuestCode == value)
            {
                return;
            }

            _remoteGuestCode = value ?? "";
            Raise(nameof(RemoteGuestCode));
        }
    }

    public string RemoteComputeStatus => _remote?.Status ?? "";

    public bool RemoteStatusIsFault =>
        RemoteComputeStatus.Contains("failed:", StringComparison.OrdinalIgnoreCase);

    public bool RemoteStatusIsPaired =>
        RemoteComputeStatus.StartsWith("Paired.", StringComparison.Ordinal);

    public bool CanRedeem => _remote?.RedeemBusy != true;

    public string RedeemButtonText => CanRedeem ? "Use their local-service" : "Checking…";

    public void RedeemRemoteCompute() => _ = ObserveRemoteAsync(() =>
        _remote?.RedeemAsync(_remoteGuestCode) ?? Task.CompletedTask);

    private async Task ObserveVpnAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VPN settings failed");
        }
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Layout.IsTv))
        {
            Raise(nameof(ShowVpnProfilePicker));

            Raise(nameof(ShowVpnQrScanner));


            Raise(nameof(ShowSavedVpnProfiles));
        }
    }

    private void OnVpnChanged()
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() =>
            {
                _vpnProfileNote = null;
                Raise(nameof(UseVpnEnabled));
                Raise(nameof(CanSupplyVpn));
                Raise(nameof(ShowVpnProfilePicker));

                Raise(nameof(ShowVpnQrScanner));


                Raise(nameof(ShowSavedVpnProfiles));
                Raise(nameof(ShowVpnDiagnostics));
                Raise(nameof(VpnStatus));
                Raise(nameof(HasVpnStatus));
                RaiseVpnIndicator();
                Raise(nameof(DnsOverHttpsAvailable));
                Raise(nameof(DnsOverHttpsNote));
                Raise(nameof(DnsOverHttpsFallbackEnabled));
                Raise(nameof(DnsOverHttpsOpacity));
                RefreshUnreachableBannerForVpn();
                SearchAgainIfTheExitConnected();
                RaiseVpnServer();
                if (_vpn?.ConnectionState == VpnConnectionState.Connected)
                {
                    _ = _vpnExit?.EnsureFreshAsync();
                }
            });
        }

        NotifyWorkQueued();
    }

    private void RaiseVpnIndicator()
    {
        _ = VpnIndicatorState; // advance the paced stage before the chip reads it
        Raise(nameof(VpnIndicatorState));
        Raise(nameof(ShowVpnIndicator));
        Raise(nameof(VpnIndicatorGlyph));
        Raise(nameof(VpnIndicatorText));
        Raise(nameof(VpnIndicatorLongText));
        Raise(nameof(VpnIndicatorUsesRemoteExit));
        Raise(nameof(VpnIndicatorIsConnected));
        Raise(nameof(VpnIndicatorIsNotConnected));
        ScheduleVpnStageStep();
    }

    /// <summary>When the chip is still catching up through stages, redraw it when the next is due.</summary>
    private void ScheduleVpnStageStep()
    {
        if (VpnStageDisplay.NextStepIn is not { } wait
            || Interlocked.Exchange(ref _vpnStageStepScheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Delay(wait + TimeSpan.FromMilliseconds(15)).ContinueWith(
            _ =>
            {
                Volatile.Write(ref _vpnStageStepScheduled, 0);
                OnVpnChanged();
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// Shown instead of <see cref="GamesServiceBanner.Unreachable"/> while VPN
    /// is connected, the only state in which games API calls go through the exit. While
    /// the VPN is off, reconnecting or down, those calls go direct and the exit is not
    /// the cause, so the generic text stays. The catalog knows nothing about the VPN;
    /// this layer does.
    /// </summary>
    public const string UnreachableWhileVpnOn =
        "Can't reach the games service while VPN is on. Check the VPN exit or turn VPN off.";

    /// <summary>
    /// The banner text for a service error. Only the catalog's generic
    /// "unreachable" text is reworded, and only while VPN is connected; every other
    /// message passes through unchanged.
    /// </summary>
    private string ResolveServiceBanner(string serviceError) =>
        serviceError == GamesServiceBanner.Unreachable && _vpn is { Enabled: true, ConnectionState: VpnConnectionState.Connected }
            ? UnreachableWhileVpnOn
            : serviceError;

    /// <summary>
    /// VPN was turned on or off while the unreachable banner is up: reword it
    /// in place (no error sound; the banner did not newly appear).
    /// </summary>
    private void RefreshUnreachableBannerForVpn()
    {
        if (_serviceError != GamesServiceBanner.Unreachable)
        {
            return;
        }

        ErrorMessage = ResolveServiceBanner(_serviceError);
    }

    private void OnVpnProfileRequested()
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() => VpnProfileRequested?.Invoke());
        }

        NotifyWorkQueued();
    }

    private async Task ObserveRemoteAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remote compute settings failed");
        }
    }

    private void OnRemoteComputeChanged()
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() =>
            {
                if (_remote?.ShareEnabled == true)
                {
                    _useOtherLocalService = false;
                }

                Raise(nameof(ShareComputeEnabled));
                Raise(nameof(RemoteInviteCode));
                Raise(nameof(HasRemoteInvite));
                Raise(nameof(UseOtherLocalService));
                Raise(nameof(ShowHostCompute));
                Raise(nameof(ShowGuestCompute));
                Raise(nameof(ShowGuestEntry));
                Raise(nameof(CanShareLocalService));
                Raise(nameof(ShowShareNeedLocalService));
                Raise(nameof(RemoteComputeStatus));
                Raise(nameof(RemoteStatusIsFault));
                Raise(nameof(RemoteStatusIsPaired));
                Raise(nameof(CanRedeem));
                Raise(nameof(RedeemButtonText));
            });
        }

        NotifyWorkQueued();
    }

    private bool _canSignOut;

    /// <summary>Heads with a real auth session show the "Sign out" entry.</summary>
    public bool CanSignOut
    {
        get => _canSignOut;
        set
        {
            if (_canSignOut == value) return;
            _canSignOut = value;
            Raise(nameof(CanSignOut));
            OnSignedInChanged(value);
        }
    }

    public void RequestSignOut()
    {
        _sounds.Play(UiSound.Select);
        _exitRetry.Disarm();
        SignOutRequested?.Invoke();
    }

    public bool HasUpdateAvailable => _offer is not null;

    public bool HasAnyUpdateAvailable => HasUpdateAvailable || HasLocalServiceUpdateAvailable;

    public bool ShowUpdateButton => HasUpdateAvailable;

    public bool UpdateIdle => !_updateBusy;

    public string UpdateButtonLabel =>
        _updateBusy ? "Updating…" : "Update";

    // A first install is pointless once a local-service turns up after the check that offered it.
    public bool HasLocalServiceUpdateAvailable =>
        _localServiceOffer is { } offer && !(offer.FirstInstall && _localServiceFound && !_localServiceUpdateBusy);

    public bool ShowLocalServiceUpdateButton => HasLocalServiceUpdateAvailable;

    public bool LocalServiceUpdateIdle => !_localServiceUpdateBusy;

    public string LocalServiceUpdateButtonLabel =>
        (_localServiceOffer, _localServiceUpdateBusy) switch
        {
            ({ FirstInstall: true }, true) => "Installing Local Service…",
            ({ FirstInstall: true } offer, false) => $"Install Local Service {offer.Version}",
            (_, true) => "Updating Local Service…",
            (null, false) => "Update Local Service",
            ({ } offer, false) => $"Update Local Service {offer.Version}",
        };

    public void RequestUpdate()
    {
        var offer = _offer;
        if (offer is null || _updateBusy)
        {
            return;
        }

        _sounds.Play(UiSound.Select);
        _updateBusy = true;
        RaiseUpdateUi();
        _ = InstallUpdateAsync(offer);
    }

    public void RequestLocalServiceUpdate()
    {
        var offer = _localServiceOffer;
        if (offer is null || _localServiceUpdateBusy)
        {
            return;
        }

        _sounds.Play(UiSound.Select);
        _localServiceUpdateBusy = true;
        _localServiceInstall = offer;
        _localServiceInstallFailed = false;
        SetLocalServiceStatus(StageText(offer, LocalServiceUpdateStage.Downloading), finished: false);
        RaiseLocalServiceUpdateUi();
        _ = InstallLocalServiceUpdateAsync(offer);
    }

    private async Task InstallUpdateAsync(DesktopUpdateOffer offer)
    {
        try
        {
            await _updates.InstallAsync(offer, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Desktop update install failed");
            SetError("Could not apply the update.");
        }
        finally
        {
            lock (_pendingLock)
            {
                _pendingUpdateUi.Enqueue(() =>
                {
                    _updateBusy = false;
                    RaiseUpdateUi();
                });
            }

            NotifyWorkQueued();
        }
    }

    /// <summary>What the Local Service install or update is doing, or how it ended. Shown outside the Menu.</summary>
    public string LocalServiceStatus { get; private set; } = string.Empty;

    public bool HasLocalServiceStatus => LocalServiceStatus.Length > 0;

    public bool LocalServiceStatusIsError { get; private set; }

    public bool CanDismissLocalServiceStatus { get; private set; }

    public void DismissLocalServiceStatus() => SetLocalServiceStatus(string.Empty, finished: false);

    private void SetLocalServiceStatus(string text, bool finished, bool error = false)
    {
        LocalServiceStatus = text;
        LocalServiceStatusIsError = error;
        CanDismissLocalServiceStatus = finished;
        Raise(nameof(LocalServiceStatus));
        Raise(nameof(HasLocalServiceStatus));
        Raise(nameof(LocalServiceStatusIsError));
        Raise(nameof(CanDismissLocalServiceStatus));
    }

    private static string StageText(LocalServiceUpdateOffer offer, LocalServiceUpdateStage stage)
    {
        var doing = stage switch
        {
            LocalServiceUpdateStage.Downloading => "downloading…",
            LocalServiceUpdateStage.Installing =>
                "installing… If you are asked for permission or a password, approve it.",
            _ => offer.FirstInstall ? "starting Local Service…" : "restarting Local Service…",
        };
        return $"{(offer.FirstInstall ? "Installing" : "Updating")} Local Service {offer.Version}: {doing}";
    }

    private void ReportLocalServiceFailure(LocalServiceUpdateOffer offer, string reason)
    {
        _localServiceInstallFailed = true;
        var text = $"Could not {(offer.FirstInstall ? "install" : "update")} Local Service {offer.Version}. "
            + $"{reason} Try again from the Menu.";
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() => SetLocalServiceStatus(text, finished: true, error: true));
        }

        NotifyWorkQueued();
    }

    private async Task InstallLocalServiceUpdateAsync(LocalServiceUpdateOffer offer)
    {
        try
        {
            await _localServiceUpdates.InstallAsync(offer, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Download/apply failures only — WaitForVersion uses ApplyFailed without throwing.
            _logger.LogError(ex, "LocalService update install failed");
            ReportLocalServiceFailure(offer, ex.Message);
        }
        finally
        {
            lock (_pendingLock)
            {
                _pendingUpdateUi.Enqueue(() =>
                {
                    _localServiceUpdateBusy = false;
                    if (!_localServiceInstallFailed)
                    {
                        SetLocalServiceStatus(
                            offer.FirstInstall
                                ? $"Local Service {offer.Version} is installed."
                                : $"Local Service updated to {offer.Version}.",
                            finished: true);
                    }

                    RaiseLocalServiceUpdateUi();
                });
            }

            NotifyWorkQueued();
        }
    }

    private void OnUpdateOfferChanged(DesktopUpdateOffer? offer)
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() =>
            {
                _offer = offer;
                RaiseUpdateUi();
            });
        }

        NotifyWorkQueued();
    }

    private void OnLocalServiceUpdateOfferChanged(LocalServiceUpdateOffer? offer)
    {
        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() =>
            {
                _localServiceOffer = offer;
                RaiseLocalServiceUpdateUi();
            });
        }

        NotifyWorkQueued();
    }

    private void OnLocalServiceUpdateApplyFailed(string message)
    {
        if (_localServiceInstall is { } offer)
        {
            ReportLocalServiceFailure(offer, message);
        }
    }

    private void OnLocalServiceUpdateStageChanged(LocalServiceUpdateStage stage)
    {
        if (_localServiceInstall is not { } offer)
        {
            return;
        }

        lock (_pendingLock)
        {
            _pendingUpdateUi.Enqueue(() => SetLocalServiceStatus(StageText(offer, stage), finished: false));
        }

        NotifyWorkQueued();
    }

    private void RaiseUpdateUi()
    {
        Raise(nameof(HasUpdateAvailable));
        Raise(nameof(HasAnyUpdateAvailable));
        Raise(nameof(ShowUpdateButton));
        Raise(nameof(UpdateIdle));
        Raise(nameof(UpdateButtonLabel));
    }

    private void RaiseLocalServiceUpdateUi()
    {
        Raise(nameof(HasLocalServiceUpdateAvailable));
        Raise(nameof(HasAnyUpdateAvailable));
        Raise(nameof(ShowLocalServiceUpdateButton));
        Raise(nameof(LocalServiceUpdateIdle));
        Raise(nameof(LocalServiceUpdateButtonLabel));
    }

    /// <summary>Focus landed on a card or menu item (throttled tick).</summary>
    public void OnFocusPulse() => _sounds.Play(UiSound.FocusMove);

    /// <summary>
    /// Forget observed scores (e.g. on sign-out) so re-appearing games stay
    /// silent. Queued for the UI-thread apply pump — the detector is only
    /// touched there (see <see cref="FlushPendingApply"/>).
    /// </summary>
    public void ResetScoreObservations()
    {
        lock (_pendingLock)
        {
            _pendingResetScores = true;
        }

        NotifyWorkQueued();
    }

    private void OnUpdateApplyFailed(string message) => SetError(message);

    public void Dispose()
    {
        StopPresence();
        if (Interlocked.Exchange(ref _rediscoveryCts, null) is { } rediscovery)
        {
            try { rediscovery.Cancel(); } finally { rediscovery.Dispose(); }
        }

        if (_vpnServerChoice is not null)
        {
            _vpnServerChoice.Changed -= OnVpnServerChanged;
        }

        if (_vpnExit is not null)
        {
            _vpnExit.Updated -= OnVpnServerChanged;
        }

        _leagueFilter.Changed -= OnFilterChanged;
        _updates.OfferChanged -= OnUpdateOfferChanged;
        _updates.ApplyFailed -= OnUpdateApplyFailed;
        _localServiceUpdates.OfferChanged -= OnLocalServiceUpdateOfferChanged;
        _localServiceUpdates.ApplyFailed -= OnLocalServiceUpdateApplyFailed;
        _localServiceUpdates.StageChanged -= OnLocalServiceUpdateStageChanged;
        if (_remote is not null)
        {
            _remote.Changed -= OnRemoteComputeChanged;
        }
    }

    private void OnFilterChanged() => Rebuild();

    private void Rebuild()
    {
        var dict = _lastGames;

        // Filter/group off the caller thread. WinAppSDK 1.8 stows a
        // 0xc000027b if we Dispatcher.Dispatch from the Rx/HTTP thread into
        // WinUI layout; HomeView drains this queue on the UI thread (timer on
        // Windows, MainThread on Android/Desktop).
        var display = dict == null
            ? new List<Game>()
            : _leagueFilter.FilterGames(dict.ToDisplay());
        var rowModels = HomeRowsBuilder.Build(display, _leagueAcronyms);

        lock (_pendingLock)
        {
            _pendingApply = new PendingApply(rowModels, display, dict);
        }

        NotifyWorkQueued();
    }

    /// <summary>
    /// Drain catalog/error/image work that arrived off the UI thread. Must run
    /// on the UI thread (HomeView starts the drain; hosts only call UpdateGames).
    /// </summary>
    public void FlushPendingApply()
    {
        string? pendingLan = null;
        string? pendingService = null;
        var hasLan = false;
        var hasService = false;
        PendingApply? apply;
        var clearResolving = false;
        var resetScores = false;
        var roster = false;
        lock (_pendingLock)
        {
            hasLan = _hasPendingLanWarning;
            pendingLan = _pendingLanWarning;
            _hasPendingLanWarning = false;
            _pendingLanWarning = null;
            hasService = _hasPendingServiceError;
            pendingService = _pendingServiceError;
            _hasPendingServiceError = false;
            _pendingServiceError = null;
            apply = _pendingApply;
            _pendingApply = null;
            clearResolving = _pendingClearResolving;
            roster = _pendingRoster;
            _pendingRoster = false;
            _pendingClearResolving = false;
            resetScores = _pendingResetScores;
            _pendingResetScores = false;
        }

        try
        {
            if (resetScores)
            {
                _matchEvents.Reset();
            }

            if (clearResolving)
            {
                foreach (var card in EnumerateCards())
                {
                    card.IsResolving = false;
                }

                // The exit may have connected while the finished search still held its card.
                SearchAgainIfTheExitConnected();
            }

            if (apply != null)
            {
                // The detector sees the FILTERED display list, so games in
                // hidden leagues are never observed and never fire. Delivery
                // (sting/toast/flash vs nothing) is the policy's call:
                // backgrounded events are dropped entirely, never queued.
                var events = _matchEvents.Observe(apply.Display);
                Apply(apply.Rows, apply.Display.Count, apply.Dict);
                DeliverMatchEvents(events);
            }

            if (hasLan)
            {
                _lanWarning = pendingLan ?? string.Empty;
            }

            if (hasService)
            {
                _serviceError = pendingService ?? string.Empty;
            }

            if (hasLan || hasService)
            {
                var banner = !string.IsNullOrWhiteSpace(_serviceError) ? ResolveServiceBanner(_serviceError) : _lanWarning;
                if (banner.Length > 0 && _errorMessage.Length == 0)
                {
                    _sounds.Play(UiSound.Error);
                }

                ErrorMessage = banner;
            }

            if (roster)
            {
                ApplyWatchers();
            }

            DrainPendingImageAssigns();
            DrainPendingUpdateUi();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Homepage UI apply failed");
        }
    }

    /// <summary>
    /// Deliver detected events AFTER the board applied, so the row/card VMs
    /// the toast borrows (league icon, badges) already carry the new state.
    /// <see cref="MatchEventNotificationPolicy.ShouldPresentEvent"/> gates
    /// everything — backgrounded or toggled-off events are dropped here,
    /// never queued for a catch-up. The watched fixture is also dropped
    /// while its stream is playing. Audio additionally requires the homepage
    /// to be the active surface (no stream playing): one sting per apply,
    /// however many events it carried, routed through UiSoundService which
    /// adds the "UI sounds" toggle + playback suppression on top.
    /// </summary>
    private void DeliverMatchEvents(IReadOnlyList<MatchEvent> events)
    {
        if (events.Count == 0 || !_notifications.ShouldPresent)
        {
            return;
        }

        var watching = _selection.CurrentGame;
        var deliverable = events
            .Where(matchEvent => _notifications.ShouldPresentEvent(matchEvent, watching))
            .ToList();
        if (deliverable.Count == 0)
        {
            return;
        }

        if (_notifications.ShouldPlayAudio)
        {
            _sounds.Play(UiSound.Goal);
        }

        foreach (var matchEvent in deliverable)
        {
            // Delivered-event stream: the homepage toast consumes it below;
            // the playback overlays (Desktop panel, Android banner, Windows
            // player grid) subscribe to the same bus.
            _events.Publish(matchEvent);

            Toast.Publish(BuildToastItem(matchEvent));

            // Synchronized card flash — only when the card is materialized
            // (a staged strip's unmaterialized tail simply has no card).
            FindCardForEvent(matchEvent)?.RequestFlash();
        }
    }

    /// <summary>
    /// One toast payload for a delivered event, borrowing the league icon and
    /// team badges from whatever the board already has materialized (the
    /// shared badge cache's ImageSources — a staged/hidden card simply has
    /// none and the monogram initials cover it). The homepage toast uses this
    /// directly; the in-playback overlays call it from their bus subscribers
    /// so every surface renders the SAME league logo + both badges.
    /// UI thread only (walks the live row/card collections).
    /// </summary>
    public MatchEventToastItem BuildToastItem(MatchEvent matchEvent)
    {
        var row = FindRowForEvent(matchEvent);
        var card = FindCardForEvent(matchEvent);
        return new MatchEventToastItem(
            matchEvent, row?.LeagueIcon, card?.HomeBadge, card?.AwayBadge);
    }

    private LeagueRowViewModel? FindRowForEvent(MatchEvent matchEvent)
    {
        var league = MatchEventPresenter.LeagueName(matchEvent);
        return Rows.FirstOrDefault(r =>
            string.Equals(r.League, league, StringComparison.OrdinalIgnoreCase));
    }

    private MatchCardViewModel? FindCardForEvent(MatchEvent matchEvent)
    {
        var key = HomeBoardDiffer.GameKey(matchEvent.Game);
        return EnumerateCards().FirstOrDefault(c =>
            string.Equals(HomeBoardDiffer.GameKey(c.Game), key, StringComparison.Ordinal));
    }

    /// <summary>
    /// Re-arms the one-shot first-card focus flag so a new HomeView, or the
    /// hide of the auth overlay, can run the initial-focus retry after this
    /// singleton already consumed the flag on an earlier view. Returns
    /// <c>true</c> when a first card was armed.
    /// </summary>
    public bool RearmInitialFocus()
    {
        if (Rows.Count == 0 || Rows[0].Cards.Count == 0)
        {
            return false;
        }

        Rows[0].Cards[0].RequestsInitialFocus = true;
        return true;
    }

    private void Apply(IReadOnlyList<LeagueRowModel> rowModels, int gameCount, IDictionary<string, List<Game>>? dict)
    {
        _menu.RefreshKnownLeagues(dict);
        if (IsMenuOpen)
        {
            RefreshLeagueToggles();
        }

        if (dict == null)
        {
            _resolvingGame = null;
        }

        var hadGames = GameCount > 0;
        lock (_pendingLock)
        {
            _pendingUiAssign.Clear();
        }

        var epoch = Interlocked.Increment(ref _imageEpoch);

        // Flip loading before materializing rows so ShowGameRows opens on the
        // same apply as the first enriched (or valve) board — never paint
        // cards under a still-true IsContentLoading (TV scroller / autofocus
        // then sit on a board that is about to reshuffle).
        var hasApiData = dict != null;
        IsContentLoading = !hasApiData;
        HasGames = gameCount > 0;
        var liveCount = rowModels.Sum(r => r.Games.Count(g => g.IsLiveForOrdering));
        Subtitle = hasApiData ? FormatSubtitle(gameCount, liveCount) : LoadingSubtitle;

        ApplyRowsDiff(rowModels);
        ApplyWatchers();

        if (!hadGames && Rows.Count > 0 && Rows[0].Cards.Count > 0)
        {
            Rows[0].Cards[0].RequestsInitialFocus = true;
        }

        GameCount = gameCount;

        GamesUpdated?.Invoke(gameCount);

        _ = LoadImagesAsync(BuildImagePlan(), epoch);
    }

    /// <summary>
    /// In-place board update (replaces the old Clear+rebuild-per-poll):
    /// <see cref="HomeBoardDiffer"/> plans a sticky ordering — rows keep their
    /// positions except on live-set transitions, the focused row never moves,
    /// card order inside a row is stable — and this method mutates the
    /// ObservableCollections to match: existing card VMs update their INPC
    /// properties in place, only real additions/removals touch the
    /// collections. Materialized card views (and loaded badges/icons) survive
    /// every poll.
    /// </summary>
    private void ApplyRowsDiff(IReadOnlyList<LeagueRowModel> rowModels)
    {
        var planned = HomeBoardDiffer.PlanRowOrder(
            Rows.Select(r => r.League).ToList(),
            rowModels,
            _lastLiveLeagues,
            _focusedLeague);

        var plannedLeagues = new HashSet<string>(
            planned.Select(r => r.League), StringComparer.OrdinalIgnoreCase);
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!plannedLeagues.Contains(Rows[i].League))
            {
                Rows.RemoveAt(i);
            }
        }

        for (var i = 0; i < planned.Count; i++)
        {
            var model = planned[i];
            var existingIdx = IndexOfRow(model.League, startAt: i);
            if (existingIdx < 0)
            {
                Rows.Insert(i, CreateRow(model));
                continue;
            }

            if (existingIdx != i)
            {
                // Re-tier move (rare: live-set transitions only, never the
                // focused row). Remove+Insert rather than Move: WinUI's
                // CollectionView Move handling is the platform this repo has
                // scar tissue with, and moved rows re-materialize anyway.
                var row = Rows[existingIdx];
                Rows.RemoveAt(existingIdx);
                Rows.Insert(i, row);
            }

            UpdateRowInPlace(Rows[i], model);
        }

        _lastLiveLeagues = new HashSet<string>(
            rowModels.Where(r => r.HasLiveGames).Select(r => r.League),
            StringComparer.OrdinalIgnoreCase);
    }

    private int IndexOfRow(string league, int startAt)
    {
        for (var i = startAt; i < Rows.Count; i++)
        {
            if (string.Equals(Rows[i].League, league, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Strip staging (<see cref="HomeLayoutState.StagedStripCards"/>, TV
    /// only): card strips are BindableLayouts, so a NEW row materializes
    /// every card the moment it binds — a 15-card cup row is one huge layout
    /// pass on the weak TV core. Over the budget, the row starts with its
    /// first N cards and owes the rest to <see cref="MaterializeNextStagedStripChunk"/>,
    /// which the view pumps in dispatcher-idle chunks. Existing rows are
    /// exempt: in-place diffs insert a handful of cards at most.
    /// </summary>
    private LeagueRowViewModel CreateRow(LeagueRowModel model)
    {
        var budget = Layout.StagedStripCards;
        if (budget <= 0 || model.Games.Count <= budget)
        {
            return new(model.League, model.HasLiveGames, model.Games.Select(CreateCard).ToList(), Layout);
        }

        var row = new LeagueRowViewModel(
            model.League,
            model.HasLiveGames,
            model.Games.Take(budget).Select(CreateCard).ToList(),
            Layout);
        _stagedStrips.Enqueue(new StagedStrip
        {
            Row = row,
            Games = model.Games,
            Epoch = _imageEpoch,
            Next = budget,
        });
        return row;
    }

    /// <summary>How many staged cards one dispatcher-idle pump tick appends.</summary>
    public const int StagedStripChunkSize = 4;

    /// <summary>Whether any row still owes staged cards to its strip. UI thread only.</summary>
    public bool HasStagedStripWork
    {
        get
        {
            PruneStaleStagedStrips();
            return _stagedStrips.Count > 0;
        }
    }

    private bool _stagedAppendsPaused;

    /// <summary>
    /// Appends yield to interaction: while a strip ScrollView is being
    /// dragged/scrolled, chunk appends would land mid-gesture and hitch the
    /// touch drag (phone field report). The view pauses on scroll events and
    /// resumes (re-kicking the pump) once the scroll goes quiet. UI thread only.
    /// </summary>
    public void PauseStagedStripAppends() => _stagedAppendsPaused = true;

    /// <summary>Scroll idle again: appends may continue (the view re-kicks the pump).</summary>
    public void ResumeStagedStripAppends() => _stagedAppendsPaused = false;

    /// <summary>
    /// Append the next chunk of staged cards (UI thread only; the view posts
    /// one call per dispatcher message so frames and D-pad input interleave).
    /// Returns true while more chunks remain. A newer apply supersedes staged
    /// work: its diff plans against the full board, so stale entries are
    /// simply dropped. While appends are paused (strip scroll in flight) this
    /// refuses without appending — the view resumes the pump on idle.
    /// </summary>
    public bool MaterializeNextStagedStripChunk()
    {
        PruneStaleStagedStrips();
        if (_stagedAppendsPaused || _stagedStrips.Count == 0)
        {
            return false;
        }

        var entry = _stagedStrips.Peek();
        var end = Math.Min(entry.Next + StagedStripChunkSize, entry.Games.Count);
        for (var i = entry.Next; i < end; i++)
        {
            entry.Row.Cards.Add(CreateCard(entry.Games[i]));
        }

        entry.Next = end;
        if (entry.Next >= entry.Games.Count)
        {
            _stagedStrips.Dequeue();
        }

        // Newly materialized cards need their badges; the plan only contains
        // still-missing images so this is cheap and idempotent.
        _ = LoadImagesAsync(BuildImagePlan(), Volatile.Read(ref _imageEpoch));

        PruneStaleStagedStrips();
        return _stagedStrips.Count > 0;
    }

    private void PruneStaleStagedStrips()
    {
        while (_stagedStrips.Count > 0 && _stagedStrips.Peek().Epoch != Volatile.Read(ref _imageEpoch))
        {
            _stagedStrips.Dequeue();
        }
    }

    private MatchCardViewModel CreateCard(Game game) =>
        new(game, Layout, OnCardPicked, OnCardFocused)
        {
            IsResolving = HomePlaybackIntent.SameGame(_resolvingGame, game),
            Watchers = WatchersOf(game),
        };

    private void UpdateRowInPlace(LeagueRowViewModel row, LeagueRowModel model)
    {
        var planned = HomeBoardDiffer.PlanCardOrder(
            row.Cards.Select(c => HomeBoardDiffer.GameKey(c.Game)).ToList(),
            model.Games);

        var plannedKeys = new HashSet<string>(
            planned.Select(HomeBoardDiffer.GameKey), StringComparer.Ordinal);
        for (var i = row.Cards.Count - 1; i >= 0; i--)
        {
            if (!plannedKeys.Contains(HomeBoardDiffer.GameKey(row.Cards[i].Game)))
            {
                row.Cards.RemoveAt(i);
            }
        }

        for (var i = 0; i < planned.Count; i++)
        {
            var game = planned[i];
            var key = HomeBoardDiffer.GameKey(game);
            var existingIdx = IndexOfCard(row, key, startAt: i);
            if (existingIdx < 0)
            {
                row.Cards.Insert(i, CreateCard(game));
                continue;
            }

            if (existingIdx != i)
            {
                var card = row.Cards[existingIdx];
                row.Cards.RemoveAt(existingIdx);
                row.Cards.Insert(i, card);
            }

            row.Cards[i].UpdateFrom(game);
            row.Cards[i].IsResolving = HomePlaybackIntent.SameGame(_resolvingGame, game);
        }

        row.Refresh(model.HasLiveGames, model.League);
    }

    private static int IndexOfCard(LeagueRowViewModel row, string key, int startAt)
    {
        for (var i = startAt; i < row.Cards.Count; i++)
        {
            if (string.Equals(HomeBoardDiffer.GameKey(row.Cards[i].Game), key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void EnqueueUiAssign(Action assign)
    {
        lock (_pendingLock)
        {
            _pendingUiAssign.Enqueue(assign);
        }

        NotifyWorkQueued();
    }

    private void DrainPendingImageAssigns()
    {
        while (true)
        {
            Action? assign;
            lock (_pendingLock)
            {
                if (_pendingUiAssign.Count == 0) return;
                assign = _pendingUiAssign.Dequeue();
            }

            try
            {
                assign();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homepage image assign failed");
            }
        }
    }

    private void DrainPendingUpdateUi()
    {
        while (true)
        {
            Action? assign;
            lock (_pendingLock)
            {
                if (_pendingUpdateUi.Count == 0) return;
                assign = _pendingUpdateUi.Dequeue();
            }

            try
            {
                assign();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Homepage update UI assign failed");
            }
        }
    }

    private void RefreshLeagueToggles()
    {
        var known = _menu.KnownLeagues;

        if (LeagueToggles.Count == known.Count
            && LeagueToggles.Select(t => t.Name).SequenceEqual(known, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var toggle in LeagueToggles)
            {
                toggle.Refresh(_menu.IsLeagueVisible(toggle.Name));
            }
            return;
        }

        LeagueToggles.Clear();
        foreach (var league in known)
        {
            LeagueToggles.Add(new LeagueToggleViewModel(
                league,
                _menu.IsLeagueVisible(league),
                (name, visible) => _leagueFilter.SetLeagueVisible(name, visible)));
        }
    }

    private sealed record RowImagePlan(
        LeagueRowViewModel Row,
        Game? IconGame,
        IReadOnlyList<CardImagePlan> Cards);

    private sealed record CardImagePlan(
        MatchCardViewModel Card,
        string? HomeBadgeUrl,
        string? AwayBadgeUrl);

    /// <summary>
    /// Snapshot of the image work still missing, taken ON the UI thread: the
    /// row/card collections are mutated in place by later applies, so the
    /// background loader must never iterate them. With in-place diff updates
    /// most refreshes produce an empty plan — icons and badges survive on the
    /// long-lived VMs (no per-poll re-decode; the loader's URL-keyed cache is
    /// only consulted for genuinely new fixtures).
    /// </summary>
    private IReadOnlyList<RowImagePlan> BuildImagePlan()
    {
        var plan = new List<RowImagePlan>(Rows.Count);
        foreach (var row in Rows)
        {
            var cards = new List<CardImagePlan>();
            foreach (var card in row.Cards)
            {
                var homeUrl = card.HomeBadge == null ? card.Game.HomeBadgeUrl : null;
                var awayUrl = card.AwayBadge == null ? card.Game.AwayBadgeUrl : null;
                if (homeUrl != null || awayUrl != null)
                {
                    cards.Add(new CardImagePlan(card, homeUrl, awayUrl));
                }
            }

            var iconGame = row.LeagueIcon == null ? row.Cards.FirstOrDefault()?.Game : null;
            if (iconGame != null || cards.Count > 0)
            {
                plan.Add(new RowImagePlan(row, iconGame, cards));
            }
        }

        return plan;
    }

    private async Task LoadImagesAsync(IReadOnlyList<RowImagePlan> plan, int epoch)
    {
        try
        {
            await LoadImagesCoreAsync(plan, epoch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Homepage image load failed");
        }
    }

    private async Task LoadImagesCoreAsync(IReadOnlyList<RowImagePlan> plan, int epoch)
    {
        foreach (var rowPlan in plan)
        {
            if (Volatile.Read(ref _imageEpoch) != epoch)
            {
                return;
            }

            if (rowPlan.IconGame != null)
            {
                var iconPath = await _assets.ResolveLeagueLogoPathAsync(rowPlan.IconGame).ConfigureAwait(false);
                var icon = await _images.LoadLocalAsync(iconPath).ConfigureAwait(false);
                if (icon != null && Volatile.Read(ref _imageEpoch) == epoch)
                {
                    EnqueueUiAssign(() => rowPlan.Row.LeagueIcon = icon);
                }
            }

            foreach (var cardPlan in rowPlan.Cards)
            {
                if (Volatile.Read(ref _imageEpoch) != epoch)
                {
                    return;
                }

                var home = await _images.LoadRemoteAsync(cardPlan.HomeBadgeUrl).ConfigureAwait(false);
                var away = await _images.LoadRemoteAsync(cardPlan.AwayBadgeUrl).ConfigureAwait(false);
                if (home == null && away == null) continue;
                if (Volatile.Read(ref _imageEpoch) != epoch)
                {
                    return;
                }

                EnqueueUiAssign(() =>
                {
                    if (home != null) cardPlan.Card.HomeBadge = home;
                    if (away != null) cardPlan.Card.AwayBadge = away;
                });
            }
        }
    }

    private static string FormatSubtitle(int gameCount, int liveCount)
    {
        var games = gameCount == 1 ? "1 game" : $"{gameCount} games";
        return liveCount > 0 ? $"{games} · {liveCount} live" : games;
    }

    private IEnumerable<MatchCardViewModel> EnumerateCards() =>
        Rows.SelectMany(r => r.Cards);

    private void OnCardPicked(MatchCardViewModel card)
    {
        _sounds.Play(UiSound.Select);

        // Whatever was waiting for the VPN exit, the viewer has moved on.
        _exitRetry.Disarm();
        _resolvingGame = card.Game;
        foreach (var other in EnumerateCards())
        {
            other.IsResolving = ReferenceEquals(other, card);
        }

        GamePicked?.Invoke(card.Game);
    }

    /// <summary>
    /// Heads call this when stream resolution finishes, fails or is cancelled,
    /// so the picked card releases its resolving highlight. Safe from any thread.
    /// </summary>
    public void OnStreamResolutionEnded()
    {
        _resolvingGame = null;
        lock (_pendingLock)
        {
            _pendingClearResolving = true;
        }

        NotifyWorkQueued();
    }

    /// <summary>
    /// Focus tracking feeds the differ's focus-row protection: the row holding
    /// the focused card never moves on refresh (not even on live-set
    /// re-tiers). UI-thread only, like all focus callbacks.
    /// </summary>
    private void OnCardFocused(MatchCardViewModel card)
    {
        _focusedLeague = Rows.FirstOrDefault(r => r.Cards.Contains(card))?.League ?? _focusedLeague;
        OnFocusPulse();
    }

    private void NotifyWorkQueued() => WorkQueued?.Invoke();

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
