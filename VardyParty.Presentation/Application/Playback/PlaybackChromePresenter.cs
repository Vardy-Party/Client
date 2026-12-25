using VardyParty.Catalog;
using VardyParty.Kernel;

namespace VardyParty.Presentation;

public enum PlaybackReportUiState
{
    Idle,
    Reporting,
    Succeeded,
    Failed,
    Unavailable
}

/// <summary>
/// Host-reported content phase used for Next / stream-toast chrome policy.
/// Hover-near Next fade is allowed only while <see cref="Playing"/>.
/// </summary>
public enum PlaybackChromeContentState
{
    /// <summary>Picture is up; Next may fade unless the pointer is near.</summary>
    Playing,
    /// <summary>Source attach / Opening — no picture yet.</summary>
    Opening,
    /// <summary>Same-stream or soft recovery in flight.</summary>
    Recovering,
    /// <summary>Pool switch / auto-advance between streams.</summary>
    Switching,
    /// <summary>Hard error / declined until the next attach.</summary>
    Error
}

public sealed record StreamToastModel(
    int Index,
    int Total,
    string? VerticalResolutionLabel,
    string? SourceLabel = null,
    string? Channel = null)
{
    public string Text => PlayerOverlayFormatter.FormatStreamToast(
        Index, Total, VerticalResolutionLabel, SourceLabel, Channel);

    /// <summary><see cref="Text"/> split around the V1/V2 chip, coloured like the video-info badge.</summary>
    public StreamIdentityParts Parts => PlayerOverlayFormatter.SplitSourceChip(Text, SourceLabel);
}

/// <summary>
/// Toolkit-free playback chrome state machine shared by Android, Windows, and
/// Linux hosts. Owns menu / video-info / stream-toast / scores visibility,
/// scores mode cycling, report status, dismiss-layer order, and command
/// entry points. Hosts bind widgets, push overlay/pool facts, and run
/// dispatcher timers.
/// </summary>
public sealed class PlaybackChromePresenter
{
    public static readonly TimeSpan StreamToastAutoHide = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ReportStatusLinger = TimeSpan.FromMilliseconds(900);

    /// <summary>
    /// While the video-info overlay is open, hosts may poll cheap player buffer
    /// APIs on this interval. Do not run when the overlay is hidden.
    /// </summary>
    public static readonly TimeSpan VideoInfoRefreshInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<string, CancellationToken, Task>? _reportBadStream;
    private readonly Func<Task>? _requestNext;
    private readonly Func<Task>? _requestPrevious;
    private readonly Action? _cleanupPool;
    private readonly VpnReconnectToastPolicy? _toastBlock;

    /// <param name="toastBlock">
    /// While this policy's "VPN reconnecting" toast is visible, the stream
    /// toast is neither requested nor shown (see <see cref="ApplyToastBlock"/>).
    /// </param>
    public PlaybackChromePresenter(
        Func<string, CancellationToken, Task>? reportBadStream = null,
        Func<Task>? requestNext = null,
        Func<Task>? requestPrevious = null,
        Action? cleanupPool = null,
        VpnReconnectToastPolicy? toastBlock = null)
    {
        _reportBadStream = reportBadStream;
        _requestNext = requestNext;
        _requestPrevious = requestPrevious;
        _cleanupPool = cleanupPool;
        _toastBlock = toastBlock;
    }

    /// <summary>
    /// Another toast (the "VPN reconnecting" one) owns the screen, so the
    /// stream toast must not show. Chrome only: the switch / recovery state
    /// itself is untouched.
    /// </summary>
    public bool IsStreamToastBlocked => _toastBlock?.BlocksOtherToasts == true;

    /// <summary>
    /// Hosts call this (on the UI thread) when
    /// <see cref="VpnReconnectToastPolicy.VisibilityChanged"/> fires. Blocking
    /// cancels a visible stream toast outright (even one held while awaiting
    /// playable content); unblocking brings back a toast that is still owed
    /// because the stream is still opening / recovering / switching / in error.
    /// A toast that merely auto-hid is not re-shown.
    /// </summary>
    public void ApplyToastBlock()
    {
        if (IsStreamToastBlocked)
        {
            if (!IsStreamToastVisible)
            {
                return;
            }

            IsStreamToastVisible = false;
            StreamToastDismissed?.Invoke(this, EventArgs.Empty);
            RaiseStateChanged();
            return;
        }

        if (ShouldHoldStreamToast
            && StreamToast is { Total: > 0 }
            && !IsStreamToastVisible)
        {
            IsStreamToastVisible = true;
            StreamToastRequested?.Invoke(this, StreamToast);
            RaiseStateChanged();
        }
    }

    public bool IsMenuVisible { get; private set; }

    /// <summary>
    /// TV remotes: D-pad Down may cycle the scores ticker. Not while the menu is open, where
    /// Down moves focus to the next item.
    /// </summary>
    public bool IsDpadDownFreeForScores => !IsMenuVisible;
    public bool IsVideoInfoVisible { get; private set; }
    public bool IsStreamToastVisible { get; private set; }
    public bool IsScoresVisible { get; private set; }
    public bool OverlayLocked => IsVideoInfoVisible;
    public ScoresTickerMode ScoresMode { get; private set; } = ScoresTickerMode.SameLeagueInPlay;
    public bool CanGoNext { get; private set; }
    public PlayerOverlayInfo? OverlayInfo { get; private set; }
    public StreamToastModel? StreamToast { get; private set; }
    public PlaybackReportUiState ReportState { get; private set; } = PlaybackReportUiState.Idle;
    public string ReportStatusText { get; private set; } = string.Empty;
    public PlaybackChromeContentState ContentState { get; private set; } = PlaybackChromeContentState.Playing;

    /// <summary>
    /// True from a player failure until playback shows a picture again (or the user leaves).
    /// While true, hosts hide the platform's own error panel (the stock Windows transport
    /// controls draw "Error: ..." for every failure, including ones the engine is about to
    /// recover from): the app chrome states the outcome (Recovering, Switching or Error)
    /// instead. A terminal <see cref="PlaybackChromeContentState.Error"/> keeps it true, so
    /// the platform panel never competes with the app's own error feedback.
    /// </summary>
    public bool IsNativeErrorPanelHidden { get; private set; }

    /// <summary>
    /// Opening / recovering / switching / error — user is waiting on a dead or
    /// not-yet-playable stream.
    /// </summary>
    public bool IsAwaitingPlayableContent =>
        ContentState is PlaybackChromeContentState.Opening
            or PlaybackChromeContentState.Recovering
            or PlaybackChromeContentState.Switching
            or PlaybackChromeContentState.Error;

    /// <summary>
    /// Hosts must show Next at full opacity and keep it tappable when true.
    /// Hover-near-only fade is OK only when <see cref="CanGoNext"/> and this is false.
    /// </summary>
    public bool IsNextForcedVisible => CanGoNext && IsAwaitingPlayableContent;

    /// <summary>
    /// While awaiting playable content, hosts must keep switch feedback visible
    /// (no auto-hide). Video-info still suppresses the toast layer, and so
    /// does the "VPN reconnecting" toast (<see cref="IsStreamToastBlocked"/>).
    /// </summary>
    public bool ShouldHoldStreamToast =>
        IsAwaitingPlayableContent && !IsVideoInfoVisible && !IsStreamToastBlocked;

    public event EventHandler? StateChanged;
    public event EventHandler<StreamToastModel>? StreamToastRequested;
    public event EventHandler? StreamToastDismissed;
    public event EventHandler? ExitRequested;
    public event EventHandler? NextStreamRequested;
    public event EventHandler? PreviousStreamRequested;

    public void SetContentState(PlaybackChromeContentState state)
    {
        if (ContentState == state) return;
        ContentState = state;

        if (ShouldHoldStreamToast
            && StreamToast is { Total: > 0 }
            && !IsStreamToastVisible
            && !IsStreamToastBlocked)
        {
            IsStreamToastVisible = true;
            StreamToastRequested?.Invoke(this, StreamToast);
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Hosts map raw player ticks into a proposed content state, then call this
    /// so <see cref="PlaybackChromeContentState.Error"/> stays sticky across
    /// Opening / None / non-established Playing until a deliberate recovery
    /// (Switching / Recovering) or established Playing.
    /// </summary>
    public static PlaybackChromeContentState ResolveFromPlayback(
        PlaybackChromeContentState previous,
        PlaybackChromeContentState proposed,
        bool hasEstablishedPlayback)
    {
        if (previous != PlaybackChromeContentState.Error)
            return proposed;

        if (proposed is PlaybackChromeContentState.Switching
            or PlaybackChromeContentState.Recovering)
        {
            return proposed;
        }

        if (proposed == PlaybackChromeContentState.Playing && hasEstablishedPlayback)
            return PlaybackChromeContentState.Playing;

        return PlaybackChromeContentState.Error;
    }

    public void ApplyOverlayInfo(PlayerOverlayInfo? info, bool whileSwitching = false)
    {
        OverlayInfo = info;
        if (info is null)
        {
            CanGoNext = false;
            RaiseStateChanged();
            return;
        }

        CanGoNext = info.Total > 1;
        var toast = new StreamToastModel(
            info.Index,
            info.Total,
            VerticalResolutionLabel: PlayerChromeText.FormatIdentityResolution(
                info.Resolution, info.ProbedResolution, whileSwitching),
            SourceLabel: info.SourceLabel,
            Channel: info.Channel);
        var indexChanged = StreamToast is null
            || StreamToast.Index != toast.Index
            || StreamToast.Total != toast.Total;

        StreamToast = toast;

        // Show (and restart auto-hide) on index/total change or while awaiting
        // playable content. Height/name-only updates refresh Text in place
        // (via StateChanged) without re-requesting the toast, so the 10s timer
        // keeps running. Do not re-show a toast that already auto-hid.
        if (info.Total > 0 && !IsVideoInfoVisible && !IsStreamToastBlocked)
        {
            if (indexChanged || ShouldHoldStreamToast)
            {
                var wasVisible = IsStreamToastVisible;
                IsStreamToastVisible = true;
                if (indexChanged || !wasVisible)
                    StreamToastRequested?.Invoke(this, toast);
            }
        }

        RaiseStateChanged();
    }

    /// <summary>The player reported a failure: hide the platform error panel until it plays again.</summary>
    public void NoteMediaFailed()
    {
        if (IsNativeErrorPanelHidden) return;
        IsNativeErrorPanelHidden = true;
        RaiseStateChanged();
    }

    /// <summary>The player is showing a picture again: let the platform controls back.</summary>
    public void NoteMediaPlaying()
    {
        if (!IsNativeErrorPanelHidden) return;
        IsNativeErrorPanelHidden = false;
        RaiseStateChanged();
    }

    public void NotifyHealthyCount(int total)
    {
        CanGoNext = total > 1;
        RaiseStateChanged();
    }

    public void ToggleMenu()
    {
        IsMenuVisible = !IsMenuVisible;
        IsReportReasonListVisible = false;
        RaiseStateChanged();
    }

    public void HideMenu()
    {
        if (!IsMenuVisible) return;
        IsMenuVisible = false;
        IsReportReasonListVisible = false;
        RaiseStateChanged();
    }

    public void ShowVideoInfo()
    {
        HideMenu();
        // Mark info visible first so ShouldHoldStreamToast no longer blocks dismiss.
        IsVideoInfoVisible = true;
        DismissStreamToast();
        RaiseStateChanged();
    }

    public void HideVideoInfo()
    {
        if (!IsVideoInfoVisible) return;
        IsVideoInfoVisible = false;
        RaiseStateChanged();
    }

    public void ToggleVideoInfo()
    {
        if (IsVideoInfoVisible) HideVideoInfo();
        else ShowVideoInfo();
    }

    public void ToggleScores()
    {
        HideMenu();
        if (IsScoresVisible)
        {
            IsScoresVisible = false;
        }
        else
        {
            ScoresMode = ScoresTickerMode.SameLeagueInPlay;
            IsScoresVisible = true;
        }

        RaiseStateChanged();
    }

    public void CycleScoresMode()
    {
        if (!IsScoresVisible) return;
        ScoresMode = ScoresTickerPolicy.Next(ScoresMode);
        RaiseStateChanged();
    }

    /// <summary>True while the menu is asking why the stream is being reported.</summary>
    public bool IsReportReasonListVisible { get; private set; }

    /// <summary>"Report stream": show or hide the reasons. Nothing is sent until one is picked.</summary>
    public void ToggleReportReasons()
    {
        IsReportReasonListVisible = IsMenuVisible && !IsReportReasonListVisible;
        RaiseStateChanged();
    }

    /// <param name="reason">One of <see cref="StreamReportReason.All"/>.</param>
    public async Task ReportBadStreamAsync(string reason, CancellationToken ct = default)
    {
        HideMenu();
        if (_reportBadStream is null)
        {
            ReportState = PlaybackReportUiState.Unavailable;
            ReportStatusText = "Report unavailable";
            RaiseStateChanged();
            return;
        }

        ReportState = PlaybackReportUiState.Reporting;
        ReportStatusText = "Reporting stream...";
        RaiseStateChanged();

        try
        {
            await _reportBadStream(reason, ct).ConfigureAwait(false);
            ReportState = PlaybackReportUiState.Succeeded;
            ReportStatusText = "Stream reported";
        }
        catch
        {
            ReportState = PlaybackReportUiState.Failed;
            ReportStatusText = "Report failed";
        }

        RaiseStateChanged();
    }

    public void ClearReportStatus()
    {
        if (ReportState == PlaybackReportUiState.Idle && ReportStatusText.Length == 0) return;
        ReportState = PlaybackReportUiState.Idle;
        ReportStatusText = string.Empty;
        RaiseStateChanged();
    }

    public async Task RequestNextStreamAsync()
    {
        if (!CanGoNext) return;
        if (_requestNext is not null)
        {
            await _requestNext().ConfigureAwait(false);
            return;
        }

        NextStreamRequested?.Invoke(this, EventArgs.Empty);
    }

    public async Task RequestPreviousStreamAsync()
    {
        if (_requestPrevious is not null)
        {
            await _requestPrevious().ConfigureAwait(false);
            return;
        }

        PreviousStreamRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Dismiss top chrome layer. Returns false when the host should Exit.
    /// Order: report reasons → menu → video info → scores.
    /// </summary>
    public bool TryDismissLayer()
    {
        if (IsReportReasonListVisible)
        {
            IsReportReasonListVisible = false;
            RaiseStateChanged();
            return true;
        }

        if (IsMenuVisible)
        {
            HideMenu();
            return true;
        }

        if (IsVideoInfoVisible)
        {
            HideVideoInfo();
            return true;
        }

        if (IsScoresVisible)
        {
            IsScoresVisible = false;
            RaiseStateChanged();
            return true;
        }

        return false;
    }

    public void Exit()
    {
        IsMenuVisible = false;
        IsReportReasonListVisible = false;
        IsVideoInfoVisible = false;
        IsScoresVisible = false;
        ContentState = PlaybackChromeContentState.Playing;
        IsNativeErrorPanelHidden = false;
        DismissStreamToast();
        ClearReportStatus();
        _cleanupPool?.Invoke();
        RaiseStateChanged();
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    public void DismissStreamToast()
    {
        if (!IsStreamToastVisible)
        {
            return;
        }

        // Auto-hide must not clear feedback while Opening / Recovering / Switching / Error.
        if (ShouldHoldStreamToast)
        {
            return;
        }

        IsStreamToastVisible = false;
        StreamToastDismissed?.Invoke(this, EventArgs.Empty);
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
