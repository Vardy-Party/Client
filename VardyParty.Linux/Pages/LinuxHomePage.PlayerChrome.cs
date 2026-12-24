using Avalonia.Input;
using Microsoft.Extensions.Logging;
using VardyParty.Catalog;
using VardyParty.Kernel;
using VardyParty.Linux.Services;
using VardyParty.Presentation;

namespace VardyParty.Linux.Pages;

public partial class LinuxHomePage
{
    private IDispatcherTimer? _streamToastHideTimer;
    private IDispatcherTimer? _tickerTimer;
    private IDispatcherTimer? _reportStatusTimer;
    private IDispatcherTimer? _videoInfoRefreshTimer;
    private double _tickerOffset;
    private bool _isNextStreamRequestInProgress;
    private Dictionary<string, List<Game>>? _latestGamesByLeague;
    private bool _playerChromeWired;
    private bool _isPlaybackBuffering;

    private void WirePlayerChrome()
    {
        if (_playerChromeWired)
        {
            return;
        }

        _playerChromeWired = true;
        var chrome = EnsurePlaybackChrome();
        AttachVpnReconnectToast(chrome);
        _chromeSubscriptions.Add(_switching.HealthyStreamsUpdated.Subscribe(_ =>
            Dispatcher.Dispatch(RefreshPlayerChromeFromSwitching)));
        _chromeSubscriptions.Add(_switching.CurrentStreamIndexChanged.Subscribe(_ =>
            Dispatcher.Dispatch(RefreshPlayerChromeFromSwitching)));
        _chromeSubscriptions.Add(_switching.OverlayInfoChanged.Subscribe(_ =>
            Dispatcher.Dispatch(OnOverlayInfoChanged)));
        _geoProbe.Updated += () => Dispatcher.Dispatch(RefreshVideoInfoText);
        _vpnExit.Updated += () => Dispatcher.Dispatch(RefreshVideoInfoText);
        _chromeSubscriptions.Add(_gameService.GamesStream.Subscribe(dict =>
            RememberGamesSnapshot(dict)));
        _videoPlayer.BufferingStateChanged += OnPlayerBufferingStateChanged;
        if (_videoPlayer is LinuxVideoPlayerService linuxPlayer)
        {
            linuxPlayer.StreamSwitchChromeChanged += OnStreamSwitchChromeChanged;
            linuxPlayer.PlaybackLifecycleChanged += OnPlaybackLifecycleChanged;
        }

        var hover = new PointerGestureRecognizer();
        hover.PointerEntered += (_, _) => ApplyCloseChip(_closeChip.OnHoverEnter());
        hover.PointerExited += (_, _) => ApplyCloseChip(_closeChip.OnHoverLeave());
        PlayerMenuButton.GestureRecognizers.Add(hover);
        NextStreamButton.GestureRecognizers.Add(hover);
        PreviousStreamButton.GestureRecognizers.Add(hover);
        FullscreenMenuButton.GestureRecognizers.Add(hover);
    }

    /// <summary>
    /// "VPN reconnecting" toast. Policy and the show/cancel/restore sequence
    /// are shared (<see cref="VpnReconnectToastBinding"/>); this head only
    /// renders the Border and cancels its own match-event toast. The page
    /// lives for the process, so the binding does too; it is kept with the
    /// other chrome subscriptions.
    /// </summary>
    private void AttachVpnReconnectToast(PlaybackChromePresenter chrome)
    {
        VpnReconnectToastLabel.Text = VpnReconnectToastPolicy.Text;
        _vpnReconnectBinding = new VpnReconnectToastBinding(
            _vpnReconnectToast,
            chrome,
            setToastVisible: visible => VpnReconnectToast.IsVisible = visible,
            cancelMatchToast: () => _playbackToast.Cancel(),
            runOnUi: action =>
            {
                if (Dispatcher.IsDispatchRequired)
                    Dispatcher.Dispatch(action);
                else
                    action();
            });
        _chromeSubscriptions.Add(_vpnReconnectBinding);
    }

    private void ResetPlayerChrome()
    {
        _streamToastHideTimer?.Stop();
        _tickerTimer?.Stop();
        _reportStatusTimer?.Stop();
        _videoInfoRefreshTimer?.Stop();
        _tickerOffset = 0;
        _isPlaybackBuffering = false;
        _playbackChrome?.DismissStreamToast();
        _playbackChrome?.ClearReportStatus();
        if (_playbackChrome is { IsMenuVisible: true })
            _playbackChrome.HideMenu();
        if (_playbackChrome is { IsVideoInfoVisible: true })
            _playbackChrome.HideVideoInfo();
        if (_playbackChrome is { IsScoresVisible: true })
            _playbackChrome.TryDismissLayer();
        ApplyPlayerChromeVisuals();
    }

    private void RefreshPlayerChromeFromSwitching()
    {
        try
        {
            SyncChromeContentStateFromPlayback();
            PushOverlayInfoFromSwitching();
            ApplyPlayerChromeVisuals();
            if (_playbackChrome?.IsVideoInfoVisible == true)
            {
                RefreshVideoInfoText();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxHome] RefreshPlayerChromeFromSwitching failed");
        }
    }

    private void OnOverlayInfoChanged()
    {
        RefreshPlayerChromeFromSwitching();
    }

    private void OnPlayerBufferingStateChanged(object? sender, bool isBuffering)
    {
        Dispatcher.Dispatch(() =>
        {
            _isPlaybackBuffering = isBuffering;
            ApplyPlayerChromeVisuals();
            if (_playbackChrome?.IsVideoInfoVisible == true)
            {
                RefreshVideoInfoText();
            }
        });
    }

    private void OnStreamSwitchChromeChanged(object? sender, EventArgs e)
    {
        Dispatcher.Dispatch(() =>
        {
            SyncChromeContentStateFromPlayback();
            if (_playbackChrome?.IsVideoInfoVisible == true)
                RefreshVideoInfoText();
            ApplyPlayerChromeVisuals();
        });
    }

    private void OnPlaybackLifecycleChanged(object? sender, EventArgs e)
    {
        Dispatcher.Dispatch(() =>
        {
            SyncChromeContentStateFromPlayback();
            PushOverlayInfoFromSwitching();
            ApplyPlayerChromeVisuals();
            if (_playbackChrome?.IsVideoInfoVisible == true)
                RefreshVideoInfoText();
        });
    }

    /// <summary>
    /// Drive shared chrome ContentState so IsNextForcedVisible / hold-toast work
    /// on Linux (mirrors Windows SyncChromeContentStateFromPlayback).
    /// </summary>
    private void SyncChromeContentStateFromPlayback()
    {
        if (_playbackChrome is null)
            return;

        var linux = _videoPlayer as LinuxVideoPlayerService;
        if (linux is null)
            return;

        var previous = _playbackChrome.ContentState;
        var snapshot = linux.SessionSnapshot;
        PlaybackChromeContentState proposed;
        if (linux.StreamSwitchInProgress)
        {
            proposed = PlaybackChromeContentState.Switching;
        }
        else if (snapshot.IsRecovering || snapshot.IsRecoveringSwitch)
        {
            proposed = PlaybackChromeContentState.Recovering;
        }
        else if (linux.PlaybackFailed)
        {
            proposed = PlaybackChromeContentState.Error;
        }
        else if (snapshot.IsPreparing)
        {
            proposed = PlaybackChromeContentState.Opening;
        }
        else
        {
            proposed = PlaybackChromeContentState.Playing;
        }

        var next = PlaybackChromePresenter.ResolveFromPlayback(
            previous,
            proposed,
            snapshot.HasEstablishedPlayback);
        _playbackChrome.SetContentState(next);
    }

    private void ApplyStreamToastTimer(bool start)
    {
        if (start)
        {
            // Hold switch feedback for the whole Opening / Switching / Error attempt.
            if (_playbackChrome?.ShouldHoldStreamToast == true)
            {
                _streamToastHideTimer?.Stop();
                return;
            }

            _streamToastHideTimer ??= CreateStreamToastHideTimer();
            _streamToastHideTimer.Stop();
            _streamToastHideTimer.Start();
        }
        else
        {
            _streamToastHideTimer?.Stop();
        }
    }

    private IDispatcherTimer CreateStreamToastHideTimer()
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = PlaybackChromePresenter.StreamToastAutoHide;
        timer.Tick += (_, _) =>
        {
            _streamToastHideTimer?.Stop();
            _playbackChrome?.DismissStreamToast();
            ApplyPlayerChromeVisuals();
        };
        return timer;
    }

    /// <summary>
    /// Toast row: prefix, the V1/V2 chip as a badge in the shared
    /// <see cref="SourceBadgeStyle"/> colours (same as Android / Windows), then the suffix.
    /// </summary>
    private void ApplyStreamToastText(StreamIdentityParts parts)
    {
        if (!parts.HasChip || parts.ChipStyle is not { } style)
        {
            StreamToastLabel.Text = parts.Text;
            StreamSourceBadge.IsVisible = false;
            StreamToastSuffixLabel.Text = string.Empty;
            StreamToastSuffixLabel.IsVisible = false;
            return;
        }

        StreamToastLabel.Text = parts.Prefix.TrimEnd();
        StreamSourceBadgeLabel.Text = parts.Chip;
        StreamSourceBadge.BackgroundColor = Microsoft.Maui.Graphics.Color.FromArgb(style.BackgroundHex);
        StreamSourceBadgeLabel.TextColor = Microsoft.Maui.Graphics.Color.FromArgb(style.ForegroundHex);
        StreamSourceBadge.IsVisible = true;
        StreamToastSuffixLabel.Text = parts.Suffix.TrimStart();
        StreamToastSuffixLabel.IsVisible = !string.IsNullOrEmpty(StreamToastSuffixLabel.Text);
    }

    private void ApplyPlayerChromeVisuals()
    {
        ApplyCloseChipVisuals();

        var chrome = _playbackChrome;
        var toast = chrome?.StreamToast;
        var toastVisible = chrome?.IsStreamToastVisible == true;
        var menuVisible = chrome?.IsMenuVisible == true;
        var infoVisible = chrome?.IsVideoInfoVisible == true;
        var scoresVisible = chrome?.IsScoresVisible == true;
        var reportVisible = chrome is not null
            && chrome.ReportState != PlaybackReportUiState.Idle
            && !string.IsNullOrEmpty(chrome.ReportStatusText);

        var needsExpanded = toastVisible || menuVisible || reportVisible;
        var chromeRevealed = _closeChip.ChipVisible || needsExpanded;

        StreamToastPanel.IsVisible = toastVisible;
        ApplyStreamToastText(toast?.Parts ?? PlayerOverlayFormatter.SplitSourceChip(null, null));

        PlaybackBufferingIndicator.IsVisible = _isPlaybackBuffering;
        PlaybackBufferingIndicator.IsRunning = _isPlaybackBuffering;

        // Force Next while Opening / Recovering / Switching / Error (shared chrome policy).
        var canSwitch = chrome?.CanGoNext == true
            && (chromeRevealed || chrome.IsNextForcedVisible);
        PreviousStreamButton.IsVisible = canSwitch;
        NextStreamCluster.IsVisible = canSwitch;
        NextStreamHintLabel.Text = toast is null
            ? string.Empty
            : PlayerChromeText.FormatStreamHint(toast.Index, toast.Total);

        PlayerMenuButton.Opacity = chromeRevealed || menuVisible ? 1 : 0;
        PlayerMenuButton.InputTransparent = !(chromeRevealed || menuVisible);
        PlayerMenuButton.IsEnabled = chromeRevealed || menuVisible;
        PlayerMenuPanel.IsVisible = menuVisible;
        BuildReportReasons();
        ReportReasonsPanel.IsVisible = chrome?.IsReportReasonListVisible == true;
        ReportStreamStatusLabel.Text = chrome?.ReportStatusText ?? string.Empty;
        ReportStreamStatusLabel.IsVisible = reportVisible;

        if (_fullscreenSession.IsFullscreen)
            FullscreenMenuButton.Text = "Exit fullscreen";
        else
            FullscreenMenuButton.Text = "Fullscreen";

        VideoInfoPanel.IsVisible = infoVisible;
        ScoresTickerRow.IsVisible = scoresVisible;
        if (infoVisible)
            StartVideoInfoRefreshTimer();
        else
            _videoInfoRefreshTimer?.Stop();
        if (scoresVisible)
        {
            RefreshScoresTickerText();
            StartTickerScroll();
        }
        else
        {
            _tickerTimer?.Stop();
        }
    }

    private void RefreshVideoInfoText()
    {
        try
        {
            // Refresh the cached exit location; the Updated handler re-renders when it lands.
            _ = _geoProbe.EnsureFreshAsync();
            _ = _vpnExit.EnsureFreshAsync();
            var linux = _videoPlayer as LinuxVideoPlayerService;
            var model = PlayerChromeText.FromPlayback(
                BuildOverlaySnapshot(),
                _switching.GetCurrentStream(),
                playbackState: _isPlaybackBuffering ? "Buffering" : "Playing",
                title: linux?.PlaybackTitle,
                sourceUrl: _switching.GetCurrentStream()?.ResolvedM3U8Url,
                refererUrl: _switching.GetCurrentStream()?.Referer,
                bufferPercent: linux?.BufferPercent);
            VideoInfoText.Text = PlayerChromeText.FormatVideoInfo(
                model,
                whileSwitching: linux?.StreamSwitchInProgress == true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[LinuxHome] RefreshVideoInfoText failed");
        }
    }

    private void StartVideoInfoRefreshTimer()
    {
        _videoInfoRefreshTimer ??= CreateVideoInfoRefreshTimer();
        if (!_videoInfoRefreshTimer.IsRunning)
            _videoInfoRefreshTimer.Start();
    }

    private IDispatcherTimer CreateVideoInfoRefreshTimer()
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = PlaybackChromePresenter.VideoInfoRefreshInterval;
        timer.Tick += (_, _) =>
        {
            if (_playbackChrome?.IsVideoInfoVisible != true)
            {
                _videoInfoRefreshTimer?.Stop();
                return;
            }

            RefreshVideoInfoText();
        };
        return timer;
    }

    private PlayerOverlayInfo? BuildOverlaySnapshot()
    {
        var current = _switching.GetCurrentStream();
        if (current == null)
        {
            return null;
        }

        var info = PlayerOverlayFormatter.BuildOverlayInfo(
            current,
            _switching.GetCurrentStreamIndex(),
            _switching.GetHealthyStreams().Count,
            current.Referer);
        if (info is null)
            return null;

        // Same as Android/Windows: prefer live player metrics over a bitstream
        // probe, and never playlist RESOLUTION. Ignore player size until the
        // new attach confirms a picture.
        var linux = _videoPlayer as LinuxVideoPlayerService;
        var metrics = linux?.GetCurrentMetrics();
        var measured = linux?.IsPlayerResolutionTrusted() == true
            && metrics?.Resolution is { } size
            ? $"{size.Width}x{size.Height}"
            : null;
        var bitrateKbps = MeasuredBitrate.ResolveKbps(
            info.BitrateKbps,
            amsBitsPerSecond: 0,
            metrics?.BitrateKbps);
        return new PlayerOverlayInfo
        {
            Index = info.Index,
            Total = info.Total,
            Channel = info.Channel,
            SourceLabel = info.SourceLabel,
            BitrateKbps = bitrateKbps,
            Resolution = measured,
            ProbedResolution = info.ProbedResolution
                ?? _switching.GetCurrentStream()?.Health?.GetProbedResolution(),
            FrameRate = metrics?.Framerate ?? info.FrameRate,
            VideoCodec = metrics?.VideoCodec ?? info.VideoCodec,
            AudioCodec = metrics?.AudioCodec ?? info.AudioCodec,
            AspectRatio = PlayerOverlayFormatter.BuildAspect(measured)
                ?? PlayerOverlayFormatter.BuildAspect(info.ProbedResolution)
                ?? info.AspectRatio,
            BufferPercent = linux?.BufferPercent ?? info.BufferPercent,
            M3u8Url = info.M3u8Url,
            RefererUrl = info.RefererUrl,
            Title = info.Title,
            VpnEnabled = _vpn.Enabled,
            Location = _geoProbe.Current?.Label,
            VpnDevice = _vpnExit.Current?.DeviceName,
            VpnExit = _vpnExit.Current?.ExitLabel
        };
    }

    private void RefreshScoresTickerText()
    {
        if (_playbackChrome is null)
            return;

        var games = ScoresTickerGames.ForTicker(EnumerateLatestGames(), _gameService);
        var watched = _selection.CurrentGame ?? _homeShell.SelectedGame;
        var linux = _videoPlayer as LinuxVideoPlayerService;
        var snapshot = ScoresTickerText.Build(
            _playbackChrome.ScoresMode,
            games,
            watched?.DisplayLeague ?? linux?.PlaybackLeague,
            watched?.DisplayHome ?? linux?.PlaybackHomeTeam,
            watched?.DisplayAway ?? linux?.PlaybackAwayTeam);
        TickerText1.Text = snapshot.FullText;
        TickerText2.Text = snapshot.FullText;
        _tickerOffset = 0;
        TickerTrack.TranslationX = 0;
    }

    private IEnumerable<Game> EnumerateLatestGames()
    {
        if (_latestGamesByLeague is { Count: > 0 })
        {
            return _latestGamesByLeague.Values.SelectMany(v => v);
        }

        if (_gamesSnapshot.Count > 0)
        {
            return _gamesSnapshot;
        }

        var fromService = _gameService.GetLatestGames();
        if (fromService is { Count: > 0 })
        {
            return fromService.Values.SelectMany(v => v);
        }

        return _viewModel.Rows.SelectMany(row => row.Cards.Select(card => card.Game));
    }

    private void RememberGamesSnapshot(Dictionary<string, List<Game>>? dict)
    {
        if (dict == null)
        {
            return;
        }

        _latestGamesByLeague = dict.ToDictionary(
            pair => pair.Key,
            pair => pair.Value?.ToList() ?? new List<Game>());
        _gamesSnapshot = FlattenGames(dict);
        if (_playbackChrome?.IsScoresVisible == true)
        {
            Dispatcher.Dispatch(RefreshScoresTickerText);
        }
    }

    private void StartTickerScroll()
    {
        _tickerTimer ??= CreateTickerTimer();
        _tickerTimer.Stop();
        _tickerTimer.Start();
    }

    private IDispatcherTimer CreateTickerTimer()
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) => AdvanceTickerMarquee();
        return timer;
    }

    private void AdvanceTickerMarquee()
    {
        if (_playbackChrome?.IsScoresVisible != true)
        {
            _tickerTimer?.Stop();
            return;
        }

        var contentWidth = Math.Max(TickerText1.Width, TickerText1.DesiredSize.Width);
        var viewportWidth = TickerViewport.Width;
        if (!TickerMarquee.ShouldLoop(contentWidth, viewportWidth))
        {
            TickerTrack.TranslationX = 0;
            TickerText2.IsVisible = false;
            TickerGap.IsVisible = false;
            return;
        }

        TickerText2.IsVisible = true;
        TickerGap.IsVisible = true;
        var period = TickerMarquee.LoopPeriod(contentWidth, 64);
        _tickerOffset = TickerMarquee.AdvanceLeft(_tickerOffset, 2, period);
        TickerTrack.TranslationX = _tickerOffset;
    }

    private void HandlePlaybackChromeKey(KeyEventArgs e)
    {
        if (_playbackChrome is null)
            return;

        switch (e.Key)
        {
            case Key.I:
                _playbackChrome.ToggleVideoInfo();
                if (_playbackChrome.IsVideoInfoVisible)
                    RefreshVideoInfoText();
                ApplyPlayerChromeVisuals();
                e.Handled = true;
                return;

            case Key.M:
                _playbackChrome.ToggleMenu();
                ApplyPlayerChromeVisuals();
                e.Handled = true;
                return;

            case Key.T:
            case Key.S:
                _playbackChrome.ToggleScores();
                ApplyPlayerChromeVisuals();
                e.Handled = true;
                return;

            case Key.R:
                _playbackChrome.CycleScoresMode();
                ApplyPlayerChromeVisuals();
                e.Handled = true;
                return;

            case Key.N:
            case Key.Right:
                _ = RequestNextStreamFromChromeAsync();
                e.Handled = true;
                return;

            case Key.P:
            case Key.Left:
                RequestPreviousStreamFromChrome();
                e.Handled = true;
                return;
        }
    }

    private void OnPlayerMenuClicked(object? sender, EventArgs e)
    {
        ApplyCloseChip(_closeChip.OnTouched());
        _playbackChrome?.ToggleMenu();
        ApplyPlayerChromeVisuals();
    }

    private void OnVideoInfoMenuClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.ShowVideoInfo();
        RefreshVideoInfoText();
        ApplyPlayerChromeVisuals();
    }

    private void OnVideoInfoCloseClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.HideVideoInfo();
        ApplyPlayerChromeVisuals();
    }

    private void OnScoresMenuClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.ToggleScores();
        ApplyPlayerChromeVisuals();
    }

    private void OnTickerCycleClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.CycleScoresMode();
        ApplyPlayerChromeVisuals();
    }

    private void OnFullscreenMenuClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.HideMenu();
        ApplyPlayerChromeVisuals();
        TogglePlaybackFullscreen();
    }

    private void OnReportStreamClicked(object? sender, EventArgs e)
    {
        _playbackChrome?.ToggleReportReasons();
        ApplyPlayerChromeVisuals();
    }

    private void BuildReportReasons()
    {
        if (ReportReasonsPanel.Children.Count > 0)
            return;

        foreach (var reason in StreamReportReason.All)
        {
            var button = new Button
            {
                Text = reason,
                BackgroundColor = ReportStreamMenuButton.BackgroundColor,
                TextColor = ReportStreamMenuButton.TextColor,
                CornerRadius = ReportStreamMenuButton.CornerRadius,
                Padding = ReportStreamMenuButton.Padding
            };
            button.Clicked += async (_, _) => await ReportStreamAsync(reason);
            ReportReasonsPanel.Children.Add(button);
        }
    }

    private async Task ReportStreamAsync(string reason)
    {
        if (_playbackChrome is null)
            return;

        await _playbackChrome.ReportBadStreamAsync(reason);
        ApplyPlayerChromeVisuals();
        _reportStatusTimer ??= CreateReportStatusTimer();
        _reportStatusTimer.Stop();
        _reportStatusTimer.Start();
    }

    private IDispatcherTimer CreateReportStatusTimer()
    {
        var timer = Dispatcher.CreateTimer();
        timer.Interval = PlaybackChromePresenter.ReportStatusLinger;
        timer.Tick += (_, _) =>
        {
            _reportStatusTimer?.Stop();
            _playbackChrome?.ClearReportStatus();
            _playbackChrome?.HideMenu();
            ApplyPlayerChromeVisuals();
        };
        return timer;
    }

    private async void OnNextStreamClicked(object? sender, EventArgs e) =>
        await RequestNextStreamFromChromeAsync();

    private void OnPreviousStreamClicked(object? sender, EventArgs e) =>
        RequestPreviousStreamFromChrome();

    private async Task RequestNextStreamFromChromeAsync()
    {
        if (_videoPlayer is not LinuxVideoPlayerService linux || _isNextStreamRequestInProgress)
        {
            return;
        }

        if (_playbackChrome?.CanGoNext != true)
        {
            return;
        }

        _isNextStreamRequestInProgress = true;
        NextStreamButton.IsEnabled = false;
        try
        {
            await linux.RequestNextStreamAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[LinuxHome] Next stream failed");
        }
        finally
        {
            _isNextStreamRequestInProgress = false;
            NextStreamButton.IsEnabled = true;
        }
    }

    private void RequestPreviousStreamFromChrome()
    {
        if (_videoPlayer is not LinuxVideoPlayerService linux || _playbackChrome?.CanGoNext != true)
        {
            return;
        }

        try
        {
            linux.RequestPreviousStream();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[LinuxHome] Previous stream failed");
        }
    }
}
