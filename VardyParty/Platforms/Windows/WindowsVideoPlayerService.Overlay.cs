using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Presentation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;

namespace VardyParty.Platforms.Windows
{
    public partial class WindowsVideoPlayerService
    {
        private sealed partial class PlayerSession
        {
            /// <summary>
            /// VPN state for the video-info overlay ("VPN: On/Off"). Null when the
            /// coordinator cannot be resolved — the overlay then omits the line.
            /// </summary>
            private static bool? ReadVpnEnabled()
            {
                try
                {
                    var vpn = VardyParty.AppServiceProvider.ServiceProvider
                        ?.GetService(typeof(VardyParty.Ports.IVpnCoordinator))
                        as VardyParty.Ports.IVpnCoordinator;
                    return vpn?.Enabled;
                }
                catch
                {
                    return null;
                }
            }

            private static VardyParty.Ports.IGeoLocationProbe? ResolveGeoProbe()
            {
                try
                {
                    return VardyParty.AppServiceProvider.ServiceProvider
                        ?.GetService(typeof(VardyParty.Ports.IGeoLocationProbe))
                        as VardyParty.Ports.IGeoLocationProbe;
                }
                catch
                {
                    return null;
                }
            }

            private static string? ReadGeoLabel() => ResolveGeoProbe()?.Current?.Label;

            private static VardyParty.Ports.IVpnExitDescriber? ResolveVpnExitDescriber() =>
                VardyParty.AppServiceProvider.VpnExitDescriber;

            /// <summary>One read per overlay so the device and exit lines come from the same snapshot.</summary>
            private static VardyParty.Ports.VpnExitDescription? ReadVpnExit() => ResolveVpnExitDescriber()?.Current;

            private void UpdateInfo()
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    var session = mediaPlayer.PlaybackSession;
                    var width = session.NaturalVideoWidth;
                    var height = session.NaturalVideoHeight;
                    ObserveDecodedPictureSize((int)width, (int)height);
                    var state = session.PlaybackState.ToString();

                    if (measuredPictureConfirmed && mediaPlayer.Source is MediaPlaybackItem item)
                        _host.ExtractVideoMetadata(item, mediaPlayer);

                    AdaptiveMediaSource? ams = null;
                    if (mediaPlayer.Source is MediaSource ms)
                        ams = ms.AdaptiveMediaSource;

                    EnrichedStream? current = null;
                    int streamIndex = 0;
                    int streamTotal = 0;
                    try
                    {
                        var switching = switchingService;
                        if (switching != null)
                        {
                            streamIndex = switching.GetCurrentStreamIndex();
                            streamTotal = switching.GetHealthyStreams().Count;
                            current = switching.GetCurrentStream();
                        }
                    }
                    catch (Exception ex) { _host.LogIgnored("ReadCurrentStreamOverlay", ex); }

                    var bitrateKbps = _host.ResolveBitrateKbps(ams, transferMeter);

                    var metrics = _host.GetCurrentMetrics();
                    var measured = pictureSizeSettler.Published is { } size
                        ? $"{size.Width}x{size.Height}"
                        : null;
                    var vpnExit = ReadVpnExit();
                    var overlay = new PlayerOverlayInfo
                    {
                        Index = streamIndex,
                        Total = streamTotal,
                        Channel = PlayerOverlayFormatter.ResolveChipOrChannelLabel(current?.Stream),
                        SourceLabel = current?.Stream?.CatalogSourceBadgeLabel,
                        Resolution = measured,
                        ProbedResolution = current?.Health?.GetProbedResolution(),
                        BitrateKbps = bitrateKbps ?? metrics?.BitrateKbps,
                        FrameRate = metrics?.Framerate is int fps ? fps : null,
                        VideoCodec = metrics?.VideoCodec,
                        AudioCodec = metrics?.AudioCodec,
                        AspectRatio = pictureSizeSettler.Published is { } aspect
                            ? PlayerOverlayFormatter.BuildAspect((uint)aspect.Width, (uint)aspect.Height)
                            : PlayerOverlayFormatter.BuildAspect(current?.Health?.GetProbedResolution()),
                        // Live HLS leaves BufferingProgress at 0 while playing — use ranges.
                        BufferPercent = ReadPlaybackBufferPercent(session),
                        M3u8Url = currentPlaybackUrl,
                        RefererUrl = _refererUrl,
                        VpnEnabled = ReadVpnEnabled(),
                        Location = ReadGeoLabel(),
                        VpnDevice = vpnExit?.DeviceName,
                        VpnExit = vpnExit?.ExitLabel
                    };

                    var model = PlayerChromeText.FromPlayback(
                        overlay,
                        current,
                        playbackState: state,
                        title: _title,
                        sourceUrl: currentPlaybackUrl,
                        refererUrl: _refererUrl,
                        bufferPercent: overlay.BufferPercent);

                    // Live-update the switch toast once the picture size is known, without
                    // restarting its auto-hide timer (ApplyStreamToastHoldVisuals is not called).
                    // This must run even when the full video-info panel is hidden — that is
                    // when the toast is actually on screen.
                    if (!chrome.IsVideoInfoVisible)
                    {
                        chrome.ApplyOverlayInfo(overlay, streamSwitchInProgress);
                        if (chrome.IsStreamToastVisible || chrome.ShouldHoldStreamToast)
                        {
                            if (chrome.StreamToast is { } toast)
                                ApplyStreamToastText(toast.Parts);
                        }
                    }

                    if (infoPanel.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
                        return;

                    ApplyVideoInfoPanel(model, streamSwitchInProgress, current?.Stream?.CatalogSourceBadgeLabel);
                });
            }


            private void ObserveDecodedPictureSize(int width, int height)
            {
                var published = pictureSizeSettler.Observe(width, height);
                measuredPictureConfirmed = published is not null;
                NoteSettledPictureSize(published);
                SchedulePictureSizeSettleTick();
            }

            private void NoteSettledPictureSize((int Width, int Height)? published)
            {
                if (published is not { Height: > 0 } size)
                    return;
                switchBack?.NoteBackupHeight(size.Height);
                try
                {
                    // A mid-play size change replaces the stream's stored height too.
                    MeasuredPictureSize.Remember(switchingService?.GetCurrentStream()?.Health, size);
                }
                catch (Exception ex) { _host.LogIgnored("RememberPictureSize", ex); }
            }

            private void SchedulePictureSizeSettleTick()
            {
                try
                {
                    pictureSizeSettleTimer?.Stop();
                    // Also ticks for a mid-play size change waiting to settle.
                    if (!pictureSizeSettler.NeedsTick)
                        return;

                    if (pictureSizeSettleTimer is null)
                    {
                        pictureSizeSettleTimer = new Microsoft.UI.Xaml.DispatcherTimer
                        {
                            Interval = DecodedPictureSizeSettler.Settle
                        };
                        pictureSizeSettleTimer.Tick += PictureSizeSettleTick;
                    }

                    pictureSizeSettleTimer.Start();
                }
                catch (Exception ex) { _host.LogIgnored("SchedulePictureSizeSettleTick", ex); }
            }

            private void PictureSizeSettleTick(object? sender, object e)
            {
                try
                {
                    pictureSizeSettleTimer?.Stop();
                    var published = pictureSizeSettler.Tick();
                    measuredPictureConfirmed = published is not null;
                    NoteSettledPictureSize(published);
                    if (pictureSizeSettler.NeedsTick)
                        pictureSizeSettleTimer?.Start();
                    ProbeVideo();
                    if (measuredPictureConfirmed && mediaPlayer.Source is MediaPlaybackItem item)
                    {
                        _host.ExtractVideoMetadata(item, mediaPlayer);
                        _host.UpdateBitrateFromAdaptiveSource(item);
                    }
                    UpdateInfo();
                }
                catch (Exception ex) { _host.LogIgnored("PictureSizeSettleTick", ex); }
            }

            /// <summary>
            /// Stream toast row: prefix text, the V1/V2 chip as a badge in the shared
            /// <see cref="SourceBadgeStyle"/> colours (same as video-info), then the suffix.
            /// </summary>
            private void ApplyStreamToastText(StreamIdentityParts parts)
            {
                if (!parts.HasChip || parts.ChipStyle is not { } style)
                {
                    streamCountText.Text = parts.Text;
                    streamSourceBadge.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    streamSuffixText.Text = string.Empty;
                    streamSuffixText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    return;
                }

                streamCountText.Text = parts.Prefix.TrimEnd();
                streamSourceBadgeText.Text = parts.Chip;
                streamSourceBadge.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    global::Windows.UI.Color.FromArgb(style.BgA, style.BgR, style.BgG, style.BgB));
                streamSourceBadgeText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    global::Windows.UI.Color.FromArgb(style.FgA, style.FgR, style.FgG, style.FgB));
                streamSourceBadge.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                streamSuffixText.Text = parts.Suffix.TrimStart();
                streamSuffixText.Visibility = string.IsNullOrEmpty(streamSuffixText.Text)
                    ? Microsoft.UI.Xaml.Visibility.Collapsed
                    : Microsoft.UI.Xaml.Visibility.Visible;
            }

            private void ApplyVideoInfoPanel(VideoInfoPanelModel model, bool whileSwitching, string? sourceLabel)
            {
                infoGameTitleText.Text = model.Title ?? string.Empty;
                infoStatusText.Text = PlayerChromeText.FormatStatusLine(model, whileSwitching);

                var indexText = PlayerChromeText.FormatStreamIdentityIndex(model);
                infoStreamIndexText.Text = indexText;
                infoStreamIndexText.Visibility = string.IsNullOrEmpty(indexText)
                    ? Microsoft.UI.Xaml.Visibility.Collapsed
                    : Microsoft.UI.Xaml.Visibility.Visible;

                var badgeStyle = SourceBadgeStyle.ForLabel(sourceLabel);
                if (badgeStyle is { } style && !string.IsNullOrWhiteSpace(sourceLabel))
                {
                    infoSourceBadgeText.Text = sourceLabel;
                    infoSourceBadge.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        global::Windows.UI.Color.FromArgb(style.BgA, style.BgR, style.BgG, style.BgB));
                    infoSourceBadgeText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        global::Windows.UI.Color.FromArgb(style.FgA, style.FgR, style.FgG, style.FgB));
                    infoSourceBadge.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                }
                else
                {
                    infoSourceBadge.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                }

                var suffix = PlayerChromeText.FormatStreamIdentitySuffix(model, whileSwitching);
                infoIdentitySuffixText.Text = suffix;
                infoIdentitySuffixText.Visibility = string.IsNullOrEmpty(suffix)
                    ? Microsoft.UI.Xaml.Visibility.Collapsed
                    : Microsoft.UI.Xaml.Visibility.Visible;

                var identityVisible = infoStreamIndexText.Visibility == Microsoft.UI.Xaml.Visibility.Visible
                    || infoSourceBadge.Visibility == Microsoft.UI.Xaml.Visibility.Visible
                    || infoIdentitySuffixText.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
                infoIdentityRow.Visibility = identityVisible
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;

                infoQualityText.Text = PlayerChromeText.FormatQualityLine(model, whileSwitching);
                infoQualityText.Visibility = string.IsNullOrEmpty(infoQualityText.Text)
                    ? Microsoft.UI.Xaml.Visibility.Collapsed
                    : Microsoft.UI.Xaml.Visibility.Visible;

                infoDetailText.Text = PlayerChromeText.FormatVideoInfoDetail(model, whileSwitching);
                infoDetailText.Visibility = string.IsNullOrEmpty(infoDetailText.Text)
                    ? Microsoft.UI.Xaml.Visibility.Collapsed
                    : Microsoft.UI.Xaml.Visibility.Visible;
            }

            private void RefreshDismissSurface()
            {
                dismissSurface.Visibility =
                    menuPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible ||
                    infoPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible
                        ? Microsoft.UI.Xaml.Visibility.Visible
                        : Microsoft.UI.Xaml.Visibility.Collapsed;
            }

            private void ShowStreamError(string message)
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    try
                    {
                        chrome.SetContentState(PlaybackChromeContentState.Error);
                        infoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                        infoGameTitleText.Text = string.Empty;
                        infoStatusText.Text = message;
                        infoStreamIndexText.Text = string.Empty;
                        infoStreamIndexText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        infoSourceBadge.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        infoIdentitySuffixText.Text = string.Empty;
                        infoIdentitySuffixText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        infoIdentityRow.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        infoQualityText.Text = string.Empty;
                        infoQualityText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        infoDetailText.Text = string.Empty;
                        infoDetailText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                        ApplyNextButtonChrome();
                        ApplyStreamToastHoldVisuals();
                    }
                    catch (Exception ex) { _host.LogIgnored("ShowStreamError", ex); }
                });
            }

            private void ShowPlayerOverlay()
            {
                var content = nativeWindow?.Content;
                if (ReferenceEquals(content, playerGrid))
                {
                    playerOverlayAttached = true;
                    return;
                }

                if (content is Microsoft.UI.Xaml.UIElement currentRoot
                    && !ReferenceEquals(currentRoot, playerGrid))
                {
                    originalContent = currentRoot;
                }

                if (nativeWindow is not null)
                    nativeWindow.Content = playerGrid;
                playerOverlayAttached = true;
                if (matchEventHandler == null) InitializeMatchToastOverlay();
                InitializeVpnReconnectToastOverlay();
                InitializePresenceNoticeOverlay();
                _host._logger.LogInformation("Player grid set as window content");
            }

            private void HidePlayerOverlay()
            {
                if (nativeWindow?.Content is Microsoft.UI.Xaml.UIElement current
                    && ReferenceEquals(current, playerGrid)
                    && originalContent is Microsoft.UI.Xaml.UIElement restored)
                {
                    nativeWindow.Content = restored;
                }

                TeardownVpnReconnectToastOverlay();
                TeardownPresenceNoticeOverlay();
                TeardownMatchToastOverlay();
                playerOverlayAttached = false;
            }

            private void HideVideoInfoPanel()
            {
                infoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                RefreshDismissSurface();
                // UpdateStreamInfo used to no-op while video-info was open; refresh Next now.
                UpdateStreamInfo();
            }

            /// <summary>
            /// Buffer fill for the video-info panel. <see cref="MediaPlaybackSession.BufferingProgress"/>
            /// is only useful while the session is actively buffering; for live HLS it stays 0
            /// once Playing. Prefer buffered/seekable time ahead of <see cref="MediaPlaybackSession.Position"/>
            /// relative to <see cref="PlaybackPolicy.DesiredLiveOffsetSeconds"/> (same target as AMS).
            /// </summary>
            private static int? ReadPlaybackBufferPercent(MediaPlaybackSession session)
            {
                try
                {
                    if (session.PlaybackState == MediaPlaybackState.Buffering
                        && session.BufferingProgress > 0)
                    {
                        return (int)Math.Clamp(Math.Round(session.BufferingProgress * 100), 0, 100);
                    }

                    var position = session.Position;
                    var targetSeconds = (double)PlaybackPolicy.DesiredLiveOffsetSeconds;
                    if (targetSeconds <= 0)
                        targetSeconds = 25;

                    var aheadSeconds = TryBufferedAheadSeconds(session, position)
                        ?? TrySeekableAheadSeconds(session, position);
                    if (aheadSeconds is double ahead && ahead >= 0)
                        return (int)Math.Clamp(Math.Round(100.0 * ahead / targetSeconds), 0, 100);

                    if (session.BufferingProgress > 0)
                        return (int)Math.Clamp(Math.Round(session.BufferingProgress * 100), 0, 100);

                    // Keep the Buffer line stable (Android always shows BufferedPercentage,
                    // including 0%). Returning null drops the row and shifts detail up.
                    return 0;
                }
                catch
                {
                    return 0;
                }
            }

            private static double? TryBufferedAheadSeconds(MediaPlaybackSession session, TimeSpan position)
            {
                try
                {
                    var ranges = session.GetBufferedRanges();
                    if (ranges == null || ranges.Count == 0)
                        return null;

                    TimeSpan? end = null;
                    foreach (var range in ranges)
                    {
                        if (range.End <= position)
                            continue;
                        // Range covering the playhead, or the nearest ahead chunk.
                        if (range.Start <= position)
                            end = range.End;
                        else if (end is null || range.End > end)
                            end = range.End;
                    }

                    return end is { } bufferedEnd
                        ? Math.Max(0, (bufferedEnd - position).TotalSeconds)
                        : null;
                }
                catch
                {
                    return null;
                }
            }

            private static double? TrySeekableAheadSeconds(MediaPlaybackSession session, TimeSpan position)
            {
                try
                {
                    // Live: seekable end is the available edge; distance from Position ≈ buffer depth.
                    var ranges = session.GetSeekableRanges();
                    if (ranges == null || ranges.Count == 0)
                        return null;

                    var liveEdge = ranges[ranges.Count - 1].End;
                    if (liveEdge <= position)
                        return 0;

                    return (liveEdge - position).TotalSeconds;
                }
                catch
                {
                    return null;
                }
            }

            private void ShowVideoInfoPanel()
            {
                streamInfoHideTimer?.Stop();
                streamInfoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                infoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                // Kick the geo probe; the Updated handler re-runs UpdateInfo when it lands.
                _ = ResolveGeoProbe()?.EnsureFreshAsync();
                _ = ResolveVpnExitDescriber()?.EnsureFreshAsync();
                UpdateInfo();
                RefreshDismissSurface();
                try { playerGrid.Focus(Microsoft.UI.Xaml.FocusState.Programmatic); } catch { }
            }

            /// <summary>
            /// Hides or restores the stock <c>MediaTransportControls</c>, which show their own
            /// error panel on any <c>MediaFailed</c>. Opacity and hit-testing only: the control
            /// stays in the tree, so no state is lost. Whether it is hidden is decided by
            /// <see cref="PlaybackChromePresenter.IsNativeErrorPanelHidden"/>; this only applies it.
            /// </summary>
            private void SuppressNativeTransportControls(bool suppressed)
            {
                try
                {
                    var controls = mediaPlayerElement?.TransportControls;
                    if (controls is null)
                    {
                        return;
                    }

                    controls.Opacity = suppressed ? 0 : 1;
                    controls.IsHitTestVisible = !suppressed;
                }
                catch (Exception ex)
                {
                    _host._logger.LogDebug(ex, "Could not change native transport controls visibility");
                }
            }

            private void ApplyChromeState()
            {
                SuppressNativeTransportControls(chrome.IsNativeErrorPanelHidden);

                menuPanel.Visibility = chrome.IsMenuVisible
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;
                reportReasonsPanel.Visibility = chrome.IsReportReasonListVisible
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;

                if (chrome.IsVideoInfoVisible)
                {
                    if (infoPanel.Visibility != Microsoft.UI.Xaml.Visibility.Visible)
                        ShowVideoInfoPanel();
                }
                else if (infoPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible
                    && chrome.ContentState != PlaybackChromeContentState.Error)
                {
                    // Error feedback uses infoPanel without chrome.IsVideoInfoVisible.
                    HideVideoInfoPanel();
                }

                if (chrome.ReportState == PlaybackReportUiState.Idle)
                {
                    reportStatusText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                }
                else
                {
                    reportStatusText.Text = chrome.ReportStatusText;
                    reportStatusText.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                }

                ApplyMenuButtonChrome();
                ApplyNextButtonChrome();
                ApplyStreamToastHoldVisuals();
                SyncScoresTickerFromChrome();
                RefreshDismissSurface();
            }

            private void ApplyMenuButtonChrome()
            {
                if (menuButton is null || menuPanel is null || menuButtonHotZone is null) return;
                menuButton.Opacity = chrome.IsMenuVisible || isPointerNearMenuButton ? 1 : 0;
                // Open menu must sit above the 120×120 hot zone (same z otherwise later
                // children win hits and Video Info / Scores under the zone stay dead).
                Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(menuPanel, chrome.IsMenuVisible ? 120 : 110);
                Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(menuButtonHotZone, 110);
            }

            private void ShowMenuButtonChrome()
            {
                if (menuButton is null) return;
                menuButton.Opacity = 1;
            }

            private void HideMenuButtonChrome()
            {
                if (menuButton is null) return;
                // Keep the affordance while the menu is open (same idea as Next forced-visible).
                if (chrome.IsMenuVisible)
                {
                    menuButton.Opacity = 1;
                    return;
                }

                menuButton.Opacity = 0;
            }

            private void SyncChromeContentStateFromPlayback()
            {
                var previous = chrome.ContentState;
                PlaybackChromeContentState proposed;
                if (streamSwitchInProgress)
                {
                    proposed = PlaybackChromeContentState.Switching;
                }
                else if (session.Snapshot.IsRecovering
                    || session.Snapshot.IsRecoveringSwitch)
                {
                    proposed = PlaybackChromeContentState.Recovering;
                }
                else
                {
                    MediaPlaybackState playbackState;
                    try { playbackState = mediaPlayer.PlaybackSession.PlaybackState; }
                    catch { playbackState = MediaPlaybackState.None; }

                    proposed = playbackState switch
                    {
                        MediaPlaybackState.Opening => PlaybackChromeContentState.Opening,
                        MediaPlaybackState.None => PlaybackChromeContentState.Opening,
                        _ => PlaybackChromeContentState.Playing
                    };
                }

                var next = PlaybackChromePresenter.ResolveFromPlayback(
                    previous,
                    proposed,
                    session.Snapshot.HasEstablishedPlayback);
                chrome.SetContentState(next);

                // Error uses infoPanel without chrome video-info; clear only when
                // leaving Error deliberately (ResolveFromPlayback cleared it).
                if (previous == PlaybackChromeContentState.Error
                    && chrome.ContentState != PlaybackChromeContentState.Error
                    && !chrome.IsVideoInfoVisible
                    && infoPanel.Visibility == Microsoft.UI.Xaml.Visibility.Visible)
                {
                    infoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    RefreshDismissSurface();
                }

                ApplyNextButtonChrome();
                ApplyStreamToastHoldVisuals();
            }

            /// <summary>
            /// Next sits at z70 while playing (hover-near fade). While awaiting a playable
            /// stream it must stay opaque and above video-info (z100) so it stays tappable.
            /// </summary>
            private void ApplyNextButtonChrome()
            {
                if (nextButtonHotZone is null || nextButtonContainer is null) return;

                var canSwitchToAnother = chrome.CanGoNext && _onNextStreamRequested != null;
                nextButtonHotZone.Visibility = canSwitchToAnother
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;

                var forced = chrome.IsNextForcedVisible;
                Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(nextButtonHotZone, forced ? 120 : 70);

                if (!canSwitchToAnother)
                {
                    isPointerNearNextButton = false;
                    nextButtonContainer.Opacity = 0;
                    nextButtonHintText.Text = string.Empty;
                    nextButtonHintText.Opacity = 0;
                    return;
                }

                if (chrome.StreamToast is { } toast)
                    nextButtonHintText.Text = $"{toast.Index}/{toast.Total}";

                nextButtonContainer.Opacity = forced || isPointerNearNextButton ? 1 : 0;
                nextButtonHintText.Opacity = forced || isPointerNearNextButton ? 1 : 0;
            }

            private void ApplyStreamToastHoldVisuals()
            {
                if (streamInfoPanel is null) return;
                if (chrome.IsVideoInfoVisible)
                {
                    streamInfoHideTimer?.Stop();
                    streamInfoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    return;
                }

                if (!chrome.IsStreamToastVisible)
                {
                    if (!chrome.ShouldHoldStreamToast)
                        streamInfoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    return;
                }

                streamInfoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                if (chrome.ShouldHoldStreamToast)
                {
                    streamInfoHideTimer?.Stop();
                    return;
                }

                EnsureStreamInfoHideTimer();
                streamInfoHideTimer!.Stop();
                streamInfoHideTimer.Start();
            }

            private void EnsureStreamInfoHideTimer()
            {
                streamInfoHideTimer ??= streamInfoPanel.DispatcherQueue.CreateTimer();
                streamInfoHideTimer.Interval = PlaybackChromePresenter.StreamToastAutoHide;
                if (streamInfoHideHandler != null) return;

                streamInfoHideHandler = (_, __) =>
                {
                    streamInfoHideTimer?.Stop();
                    chrome.DismissStreamToast();
                    if (!chrome.IsStreamToastVisible)
                        streamInfoPanel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                };
                streamInfoHideTimer.Tick += streamInfoHideHandler;
            }

            private void ShowNextButtonChrome()
            {
                if (nextButtonHotZone.Visibility != Microsoft.UI.Xaml.Visibility.Visible) return;
                nextButtonContainer.Opacity = 1;
                if (!string.IsNullOrWhiteSpace(nextButtonHintText.Text))
                    nextButtonHintText.Opacity = 1;
            }

            private void HideNextButtonChrome()
            {
                // Hover-near fade is only for actively playing content.
                if (chrome.IsNextForcedVisible)
                {
                    nextButton.Background = nextBgNormal;
                    nextButtonContainer.Opacity = 1;
                    if (!string.IsNullOrWhiteSpace(nextButtonHintText.Text))
                        nextButtonHintText.Opacity = 1;
                    return;
                }

                nextButtonContainer.Opacity = 0;
                nextButton.Background = nextBgNormal;
                nextButtonHintText.Opacity = 0;
            }

            private void UpdateStreamInfo()
            {
                if (switchingService == null) return;
                try
                {
                    var total = switchingService.GetHealthyStreams().Count;
                    var index = switchingService.GetCurrentStreamIndex();
                    var current = switchingService.GetCurrentStream();

                    var measured = pictureSizeSettler.Published is { } settled
                        ? $"{settled.Width}x{settled.Height}"
                        : null;

                    var vpnExit = ReadVpnExit();
                    var overlay = new PlayerOverlayInfo
                    {
                        Index = index,
                        Total = total,
                        Channel = PlayerOverlayFormatter.ResolveChipOrChannelLabel(current?.Stream),
                        SourceLabel = current?.Stream?.CatalogSourceBadgeLabel,
                        Resolution = measured,
                        ProbedResolution = current?.Health?.GetProbedResolution(),
                        Title = PlayerOverlayFormatter.ResolveChipOrChannelLabel(current?.Stream),
                        VpnEnabled = ReadVpnEnabled(),
                        Location = ReadGeoLabel(),
                        VpnDevice = vpnExit?.DeviceName,
                        VpnExit = vpnExit?.ExitLabel
                    };
                    chrome.ApplyOverlayInfo(overlay, streamSwitchInProgress);
                    chrome.NotifyHealthyCount(total);

                    var hasChanged = total != lastStreamTotal || index != lastStreamIndex;
                    lastStreamTotal = total;
                    lastStreamIndex = index;
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        ApplyNextButtonChrome();

                        // Toast stays hidden under the video-info panel.
                        if (chrome.IsVideoInfoVisible)
                            return;

                        var toastText = chrome.StreamToast?.Text
                            ?? PlayerOverlayFormatter.FormatStreamToast(
                                index, total, measured ?? overlay.ProbedResolution,
                                overlay.SourceLabel, overlay.Channel);
                        // One row: index, coloured V1/V2 chip (video-info colours), name, height.
                        ApplyStreamToastText(PlayerOverlayFormatter.SplitSourceChip(
                            toastText, chrome.StreamToast?.SourceLabel ?? overlay.SourceLabel));

                        // Restart auto-hide only when the stream index/total changes, or
                        // while awaiting playable content. Height-only refreshes already
                        // updated the text above and must not reset the 10s timer.
                        if (total > 0 && (hasChanged || chrome.ShouldHoldStreamToast))
                            ApplyStreamToastHoldVisuals();
                    });
                }
                catch (Exception ex) { _host.LogIgnored("UpdateStreamInfo", ex); }
            }
        }
    }
}
