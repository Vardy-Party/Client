#if ANDROID
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Streaming;

namespace VardyParty.Platforms.Android
{
    public partial class NativeVideoActivity
    {
        // Android: ExoPlayer reports READY for audio-only HLS, so a stream is only
        // "working" once it shows a picture (docs/STREAM_PLAYBACK_RULES.md "Audio-only streams").
        private readonly PlaybackSessionController _session = CreateSession();
        private long _videoSeenGeneration = -1;
        private readonly DrawnPictureWatch _drawnPicture = new();
        private PlaylistReloadSession? _playlistReloadSession;
        private SwitchBackRunner? _switchBack;

        private static PlaybackSessionController CreateSession()
        {
            var session = new PlaybackSessionController();
            session.EnableVideoConfirmation();
            return session;
        }

        private void ClearMeasuredPicture()
        {
            _pictureSizeSettler.Reset();
            CancelPictureSizeSettleTick();
            _videoWidth = null;
            _videoHeight = null;
        }

        private void ObserveDecodedPictureSize(int width, int height)
        {
            var published = _pictureSizeSettler.Observe(width, height);
            ApplySettledPictureSize(published);
            SchedulePictureSizeSettleTick();
        }

        private void ApplySettledPictureSize((int Width, int Height)? published)
        {
            if (published is { } size)
            {
                _videoWidth = size.Width;
                _videoHeight = size.Height;
                // A mid-play size change replaces the stream's stored height too.
                MeasuredPictureSize.Remember(_switching?.GetCurrentStream()?.Health, size);
            }
            else
            {
                _videoWidth = null;
                _videoHeight = null;
            }
        }

        private void SchedulePictureSizeSettleTick()
        {
            CancelPictureSizeSettleTick();
            if (!_pictureSizeSettler.NeedsTick)
                return;
            _pictureSizeSettleHandler ??= new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);
            _pictureSizeSettleRunnable ??= new Java.Lang.Runnable(PictureSizeSettleTick);
            _pictureSizeSettleHandler.PostDelayed(
                _pictureSizeSettleRunnable,
                (long)DecodedPictureSizeSettler.Settle.TotalMilliseconds);
        }

        private void PictureSizeSettleTick()
        {
            try
            {
                ApplySettledPictureSize(_pictureSizeSettler.Tick());
                if (_pictureSizeSettler.NeedsTick)
                    SchedulePictureSizeSettleTick();
                UpdateOverlayFromCurrentStream();
            }
            catch (Exception ex) { LogIgnored("PictureSizeSettleTick", ex); }
        }

        private void CancelPictureSizeSettleTick()
        {
            if (_pictureSizeSettleHandler is null || _pictureSizeSettleRunnable is null)
                return;
            _pictureSizeSettleHandler.RemoveCallbacks(_pictureSizeSettleRunnable);
        }

        /// <summary>ExoPlayer showed a picture for the current attach (first frame or a real video size).</summary>
        private void NoteVideoSeen(string signal, bool frameSent = false)
        {
            // A frame of the stream being replaced (player not yet handed the session's URL)
            // must not confirm the new attach.
            if (!PlaybackPolicy.IsPictureForCurrentAttach(_m3u8Url, _session.Snapshot.CurrentUrl))
                return;
            var gen = CurrentAttachGeneration;
            if (Interlocked.Exchange(ref _videoSeenGeneration, gen) != gen)
            {
                _logger?.LogInformation("[NativeVideoActivity] Video confirmed ({Signal})", signal);
                EndStreamSwitchOverlayScrub();
            }
            if (_drawnPicture.Note(gen, frameSent, DateTimeOffset.UtcNow))
                _logger?.LogInformation("[NativeVideoActivity] First frame sent to the surface");
            if (_videoHeight is > 0)
                EnsureSwitchBackRunner().NoteBackupHeight(_videoHeight);
            ProbeVideo();
        }

        /// <summary>Client#383: what the player and its view look like once the picture should be on screen.</summary>
        private void LogPictureSnapshot()
        {
            try
            {
                if (_player == null
                    || !_drawnPicture.IsSnapshotDue(CurrentAttachGeneration, DateTimeOffset.UtcNow, PlaybackPolicy.NoVideoTimeout))
                    return;
                var counters = _player.VideoDecoderCounters;
                var surface = (_playerView?.VideoSurfaceView as global::Android.Views.SurfaceView)?.Holder?.Surface;
                _logger?.Log(
                    _drawnPicture.FrameSent ? LogLevel.Information : LogLevel.Warning,
                    "[NativeVideoActivity] Picture snapshot: frameSent={Sent}, state={State}, rendered={Rendered}, dropped={Dropped}, view={Width}x{Height}, shown={Shown}, surfaceValid={SurfaceValid}",
                    _drawnPicture.FrameSent, _player.PlaybackState,
                    counters?.RenderedOutputBufferCount, counters?.DroppedBufferCount,
                    _playerView?.Width, _playerView?.Height, _playerView?.IsShown, surface?.IsValid);
            }
            catch (Exception ex) { LogIgnored("LogPictureSnapshot", ex); }
        }

        /// <summary>Gives the session its stall-limit clock tick.</summary>
        private void CheckForStall()
        {
            try { _engine.Raise(MediaEngineEvent.StallCheck(CurrentAttachGeneration)); }
            catch (Exception ex) { LogIgnored("CheckForStall", ex); }
        }

        /// <summary>
        /// Tells the session whether this attach has shown video. Called on READY, on the
        /// first picture and on every status-watchdog tick until confirmed; the session fails
        /// the stream with "No video (audio only)" after its no-video timeout.
        /// </summary>
        private void ProbeVideo()
        {
            try
            {
                if (_session.Snapshot.IsVideoConfirmed || _player == null)
                    return;
                var gen = CurrentAttachGeneration;
                _engine.Raise(MediaEngineEvent.VideoProbe(gen, Interlocked.Read(ref _videoSeenGeneration) == gen));
            }
            catch (Exception ex) { LogIgnored("ProbeVideo", ex); }
        }

        /// <summary>Puts the pool index back on the row that is playing (no re-attach); falls back to Previous.</summary>
        private void RevertIndexToPlaying()
        {
            if (_pool?.RevertIndexToPlayingUrl(_m3u8Url) == true)
                return;
            if (_pool?.FindPlayingRow(_m3u8Url, null) is { } playing && ReferenceEquals(playing, _switching?.GetCurrentStream()))
                return;
            _switching?.SwitchToPreviousStream();
        }

        private void RunWithIndexSwitchSuppressed(Action action)
        {
            var previous = _suppressIndexDrivenSwitch;
            _suppressIndexDrivenSwitch = true;
            try { action(); }
            finally { _suppressIndexDrivenSwitch = previous; }
        }
        /// <summary>
        /// Handed every fact through the shared diagnostics sampler, so a stall on the TV leaves a
        /// <c>[PlayDiag]</c> line (CPU, memory, bitrate, in-flight work) like Windows does. Built in the
        /// constructor with <see cref="PlaybackDiagnostics.CreateEngine"/>, the same factory Windows uses.
        /// The container is still the static <see cref="VardyParty.AppServiceProvider"/>, because the OS
        /// creates this activity and cannot inject the sampler.
        /// </summary>
        private readonly DelegatingMediaEngine _engine;
        private PlaybackPoolCommandActions? _pool;
        private bool _suppressIndexDrivenSwitch;

        private long CurrentAttachGeneration => _session.Snapshot.AttachGeneration;

        private void SyncHealthyStreamCount()
        {
            _session.SetHealthyStreamCount(_switching?.GetHealthyStreams().Count ?? 0);
        }

        /// <returns>True when the session accepted a user next/previous advance.</returns>
        private bool DispatchEngine(MediaEngineEvent engineEvent)
        {
            try
            {
                // The pool grows (find phase) and shrinks (drops) during the session.
                // Refresh the count before EVERY event: a stale count of 1 used to turn
                // an established error into "Closing playback session" while the pool
                // still had streams (17:08:43 UK time, 31 Oct 2026).
                SyncHealthyStreamCount();

                var cmd = PlaybackCommand.FromEffects(_session.Handle(engineEvent));
                ApplyPlaybackCommand(cmd);
                return cmd.SwitchPoolToNext || cmd.SwitchPoolToPrevious;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] DispatchEngine failed ({Kind})", engineEvent.Kind);
                return false;
            }
        }

        private void AttachViaSession(string url, bool usedCachedUrl = false, bool force = false)
        {
            SyncHealthyStreamCount();
            ApplyPlaybackCommand(PlaybackCommand.FromEffects(_session.BeginAttach(url, usedCachedUrl, force)));
        }

        private SwitchBackRunner EnsureSwitchBackRunner()
            => _switchBack ??= SwitchBackRunner.Create(
                _session,
                _switching,
                VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(ISwitchBackProbe)) as ISwitchBackProbe,
                settledHeight: () => _pictureSizeSettler.Published?.Height,
                runOnUi: SwitchBackRunner.Dispatch(RunOnUiThread),
                log: msg => _logger?.LogInformation("{Message}", msg));

        private void ApplyPlaybackCommand(PlaybackCommand cmd)
        {
            PlaybackCommandExecutor.Apply(cmd, new NativePlaybackCommandHost(this));
        }

        internal void EnsurePool()
        {
            if (_switching == null)
            {
                _pool = null;
                return;
            }

            _pool = new PlaybackPoolCommandActions(
                _session,
                _switching,
                _resolveFresh,
                (url, usedCached, force) => RunOnUiThread(() => AttachViaSession(url, usedCached, force)),
                cmd => RunOnUiThread(() => ApplyPlaybackCommand(cmd)),
                () => RunOnUiThread(ClearMeasuredPicture));
        }

        private sealed class NativePlaybackCommandHost(NativeVideoActivity activity) : IPlaybackCommandHost
        {
            public void BeginIndexSwitchSuppression() => activity._suppressIndexDrivenSwitch = true;

            public void EndIndexSwitchSuppression() => activity._suppressIndexDrivenSwitch = false;

            public void ClearCurrentResolvedUrl() => activity._pool?.ClearCurrentResolvedUrl();

            public void RemoveCurrentFromPool() => activity._pool?.RemoveCurrentFromPool();

            public void SyncHealthyStreamCount() => activity._pool?.SyncHealthyStreamCount();

            public void ReportFailed(string? reason) => activity.PostHealthError(reason);

            public void ReportDeclined(string? reason) => activity.PostHealthError(reason);

            public void ReportWorking() => activity.ReportPlaybackStarted();

            public void MarkEstablished()
            {
                // Session established flag is owned by PlaybackSessionController.Handle(Ready).
            }

            public void RaiseBuffering(bool isBuffering)
            {
                AndroidVideoPlayerService.ReportBufferingState(isBuffering);
                if (isBuffering)
                {
                    activity.PostHealthBuffering();
                }
            }

            public void Attach(string url, bool isRevert)
            {
                if (isRevert)
                {
                    activity._logger?.LogWarning("[NativeVideoActivity] Reverting to last good stream: {Url}", AttachLogMessages.SourceOrUnknown(url));
                }

                // Pool switches used to keep Intent/first-stream headers (often dembed.st)
                // while health checks used each stream's LS Referer — ExoPlayer then 403s.
                activity.ApplySoakHeadersForPlaybackUrl(url);
                _ = activity._engine.AttachAsync(url, activity._requestHeaders);
            }

            public void RevertPoolIndexTo(string url) => activity._pool?.RevertIndexToPlayingUrl(url);

            public void AttachCurrentAfterRemove() => _ = activity._pool?.AttachCurrentFromPoolAsync();

            public void RetryFreshResolve() => _ = activity._pool?.RetryFreshResolveAsync();

            public void StopEngine() => activity.StopAndReleasePlayer(release: false);

            public void CloseSession(string reason)
            {
                activity._logger?.LogWarning("[NativeVideoActivity] Closing playback session: {Reason}", reason);
                activity.BeginClosing();
                activity.ReportPlaybackClosed(reason);
                activity.Finish();
            }

            public void SwitchPoolToNext() => _ = AndroidVideoPlayerService.RequestNextStream();

            public void SwitchPoolToPrevious() => activity._pool?.SwitchPoolToPrevious();

            public void NotifyApplyFailed(Exception exception)
                => activity._logger?.LogWarning(exception, "[NativeVideoActivity] ApplyPlaybackCommand failed");

            public void ConsiderSwitchBack(PlaybackCommand cmd)
                => activity.EnsureSwitchBackRunner().Consider(cmd);

            /// <summary>Short accurate failure text (e.g. "Stream refused (403) - trying the next stream").</summary>
            public void ShowFailureToUser(string userText)
            {
                if (string.IsNullOrWhiteSpace(userText) || activity.IsLifecycleClosing)
                    return;
                activity._logger?.LogInformation("[NativeVideoActivity] Showing failure: {Text}", userText);
                activity.ShowSwitchStatusToast(userText);
            }
        }

        /// <summary>
        /// Crowd-health key for in-player reports: the pool row's catalog URL (the
        /// same key the resolver uses), not the CDN embed referer.
        /// </summary>
        private (string? StreamUrl, string? StreamName) CurrentHealthIdentity()
            => StreamHealthIdentity.ResolvePlaybackReportIdentity(_switching?.GetCurrentStream(), _m3u8Url, _refererUrl);

        private void PostHealthError(string? error)
        {
            if (_healthReporter == null) return;
            try
            {
                var (url, name) = CurrentHealthIdentity();
                _ = _healthReporter.ReportPlaybackErrorAsync(url, _refererUrl, name, error: error);
            }
            catch (Exception ex) { LogIgnored("ReportPlaybackError", ex); }
        }

        private void PostHealthBuffering()
        {
            if (_healthReporter == null) return;
            try
            {
                var metrics = BuildPlaybackMetrics(isBuffering: true);
                var (url, name) = CurrentHealthIdentity();
                _ = _healthReporter.ReportBufferingAsync(url, _refererUrl, name, metrics: metrics);
            }
            catch (Exception ex) { LogIgnored("ReportBuffering", ex); }
        }

        /// <summary>
        /// Media3 reports <c>ERROR_CODE_BEHIND_LIVE_WINDOW</c> when live HLS falls behind the
        /// sliding window, and <c>PlaylistStuckException</c> when the live media playlist stops
        /// advancing. Linux LibVLC reconnects; ExoPlayer needs an explicit seek-to-live-edge +
        /// prepare. Both share <see cref="PlaybackPolicy.MaxLiveHlsRecoveries"/>. Returns true
        /// when recovery was attempted.
        /// </summary>
        private bool TryRecoverBehindLiveWindow(AndroidX.Media3.Common.PlaybackException error)
        {
            if (!IsRecoverableLiveHlsStall(error))
                return false;

            var generation = CurrentAttachGeneration;
            if (_behindLiveWindowRecoveryGeneration != generation)
            {
                _behindLiveWindowRecoveryGeneration = generation;
                _behindLiveWindowRecoveries = 0;
            }

            if (!PlaybackPolicy.ShouldAttemptLiveHlsRecovery(_behindLiveWindowRecoveries, _m3u8Url))
            {
                _logger?.LogWarning(
                    "[NativeVideoActivity] Behind live window recoveries exhausted ({Count}) — escalating",
                    _behindLiveWindowRecoveries);
                return false;
            }

            if (_player == null || string.IsNullOrWhiteSpace(_m3u8Url))
                return false;

            var stuckPlaylist = PlaybackPolicy.IsStuckLivePlaylistFailure(
                error.Message,
                DescribeCauses(error));

            // Reloading the MediaSource on PlaylistStuck (TV 257 20:20:21) froze
            // the picture for ~8s and can re-show already-watched segments. Switch
            // instead; option 2 keeps the row recovering.
            if (stuckPlaylist)
            {
                _logger?.LogInformation(
                    "[NativeVideoActivity] Live HLS stall — switching rather than reloading a stuck playlist");
                return false;
            }

            _behindLiveWindowRecoveries++;
            _session.PlayedSegments.ArmTrimOnce();

            try
            {
                // Position discontinuity / new prepare: forget history and let the tracker
                // derive Buffering (and Started) from the player instead of latching by hand.
                _isPreparing = true;
                _playerFaulted = false;
                _statusTracker.Reset();

                _logger?.LogWarning(
                    "[NativeVideoActivity] Live HLS stall — seeking to live edge (attempt {Attempt}/{Max})",
                    _behindLiveWindowRecoveries,
                    PlaybackPolicy.MaxLiveHlsRecoveries);

                _player.SeekToDefaultPosition();
                _player.Prepare();
                _player.PlayWhenReady = true;
                RefreshPlaybackStatus();
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "[NativeVideoActivity] Behind live window recovery failed");
                return false;
            }
        }

        private static bool IsRecoverableLiveHlsStall(AndroidX.Media3.Common.PlaybackException error)
            => PlaybackPolicy.IsRecoverableExoLiveHlsStall(error.ErrorCode, error.Message, DescribeCauses(error));

        /// <summary>
        /// The engine Error message: the message, the code name, then the cause
        /// chain. The shared controller can then tell an expired token (fresh
        /// /play) from a dead CDN (switch).
        /// </summary>
        private static string BuildEngineErrorMessage(AndroidX.Media3.Common.PlaybackException error)
            => PlaybackPolicy.BuildEngineErrorMessage(error.Message, error.ErrorCode, DescribeCauses(error));

        private static string? DescribeCauses(AndroidX.Media3.Common.PlaybackException error)
        {
            string? causeSummary = null;
            try
            {
                var parts = new System.Collections.Generic.List<string>();
                for (var cause = error.Cause; cause != null; cause = cause.Cause)
                {
                    var name = cause.Class?.Name ?? cause.GetType().FullName;
                    if (!string.IsNullOrEmpty(name))
                        parts.Add(name);
                    if (!string.IsNullOrEmpty(cause.Message))
                        parts.Add(cause.Message);
                }

                if (parts.Count > 0)
                    causeSummary = string.Join(' ', parts);
            }
            catch
            {
                // Ignore cause walk failures — ErrorCode / message checks remain.
            }

            return causeSummary;
        }

        /// <summary>
        /// Headers ExoPlayer sends for this attach: the row's own (V2 / LocalService Referer,
        /// Origin, UA, Cookie) plus a browser UA and Referer/Origin filled in from the row -
        /// <see cref="PlaybackRequestHeaders"/>, the rule Windows applies per segment. Before
        /// round 13 a row with headers (e.g. Cookie only) went out without UA/Referer.
        /// </summary>
        private System.Collections.Generic.Dictionary<string, string?> BuildPlaybackRequestHeaders()
        {
            var headers = new System.Collections.Generic.Dictionary<string, string?>(
                System.StringComparer.OrdinalIgnoreCase);
            foreach (var pair in PlaybackRequestHeaders.ForContext(
                         new PlaybackRequestContext(_refererUrl ?? string.Empty, _requestHeaders)))
            {
                headers[pair.Key] = pair.Value;
            }

            return headers;
        }

        /// <summary>
        /// Every attach (switch, revert, retry) sends the headers of the row whose URL is
        /// attached; a URL of no pool row (mirror retry) keeps the current ones. Before round 13
        /// a row without headers / Referer kept the PREVIOUS stream's (403 on its CDN).
        /// </summary>
        private void ApplySoakHeadersForPlaybackUrl(string? m3u8Url)
        {
            if (string.IsNullOrWhiteSpace(m3u8Url) || _switching is null)
                return;

            ApplyRequestContext(PlaybackRowRequestContext.ForUrl(
                _switching,
                m3u8Url,
                new PlaybackRequestContext(_refererUrl ?? string.Empty, _requestHeaders)));
        }

        /// <summary>The row's Referer (else its page) and its own headers - never the previous row's.</summary>
        private void ApplySoakHeadersFromStream(EnrichedStream? stream)
        {
            if (stream is null)
                return;

            ApplyRequestContext(PlaybackRowRequestContext.ForRow(stream));
        }

        private void ApplyRequestContext(PlaybackRequestContext context)
        {
            if (!string.Equals(context.Referer, _refererUrl, StringComparison.Ordinal))
                _logger?.LogInformation("[NativeVideoActivity] Playback Referer: {Referer}", LogRedaction.RedactUrls(context.Referer));
            _refererUrl = context.Referer;
            _requestHeaders = context.Headers;
        }

        /// <summary>
        /// Loader-thread callback for every data-source open of attach <paramref name="generation"/>
        /// (status 0 = opened). Refused downloads (401/403) go to the session's quick-fail rule
        /// (<see cref="PlaybackPolicy.MaxConsecutiveRefusedDownloads"/> in a row = hard error,
        /// "Stream refused (403) - trying the next stream"), as on Windows; ExoPlayer's own
        /// error used to come only after its load retries.
        /// </summary>
        private Action<int> DownloadOutcomeReporter(long generation) => status =>
        {
            try
            {
                if (PlaybackPolicy.IsRefusedStatus(status))
                {
                    Interlocked.Exchange(ref _refusedDownloadPending, 1);
                    RunOnUiThread(() => OnRefusedDownload(generation, status));
                }
                else if (status == 0 && Interlocked.Exchange(ref _refusedDownloadPending, 0) == 1)
                {
                    RunOnUiThread(() =>
                    {
                        if (generation == CurrentAttachGeneration)
                            _session.NotifyDownloadSuccess();
                    });
                }
            }
            catch (Exception ex) { LogIgnored("DownloadOutcome", ex); }
        };

        private int _refusedDownloadPending;
        private long _refusedFailedGeneration = -1;

        private void OnRefusedDownload(long generation, int status)
        {
            try
            {
                if (IsLifecycleClosing || generation != CurrentAttachGeneration)
                    return;

                _logger?.LogWarning("[NativeVideoActivity] Download refused (HTTP {Status}) for {Url}", status, AttachLogMessages.SourceOrUnknown(_m3u8Url));
                SyncHealthyStreamCount();
                var cmd = PlaybackCommand.FromEffects(
                    _session.NotifyDownloadFailure($"Segment download failed (status={status})", status));
                if (cmd.IsNoOp)
                    return;

                // ExoPlayer's own error for these refusals (after its retries) is the same failure.
                _refusedFailedGeneration = generation;
                ApplyPlaybackCommand(cmd);
            }
            catch (Exception ex) { LogIgnored("OnRefusedDownload", ex); }
        }

        /// <summary>True when the player error is the refused-download failure already acted on.</summary>
        private bool IsRefusalAlreadyHandled() => _refusedFailedGeneration == CurrentAttachGeneration;

        private void OnPlayingTokenReady(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;
            RunOnUiThread(() =>
            {
                if (IsLifecycleClosing || string.IsNullOrEmpty(_m3u8Url)
                    || string.Equals(url, _m3u8Url, StringComparison.Ordinal))
                    return;
                // Same ExoPlayer. Its next playlist reload fetches this URL, so the
                // decoder and the buffered segments are not torn down.
                PlayingPlaylistRedirect.Arm(_m3u8Url, url);
                _session.NoteRefreshedPlayingUrl(url);
                _m3u8Url = url;
                _logger?.LogInformation(
                    "[LinkRefresh] Next playlist reload will use the new token {Url}",
                    AttachLogMessages.SourceOrUnknown(url));
            });
        }

        /// <summary>
        /// Sit behind the live edge so ExoPlayer can actually fill a buffer. LoadControl
        /// only loads around the playhead; on live HLS there is nothing ahead of the edge,
        /// so without this target offset brief stalls become BehindLiveWindow. Matches
        /// Windows <c>DesiredLiveOffset</c>. Target prefers
        /// <see cref="PlaybackPolicy.DesiredLiveOffsetSeconds"/>; min stays low (3s) so
        /// short CDN sliding windows remain playable instead of thrashing BehindLiveWindow.
        /// </summary>
        private static void ApplyLiveBackoff(AndroidX.Media3.Common.MediaItem.Builder builder)
        {
            var targetMs = PlaybackPolicy.DesiredLiveOffsetSeconds * 1000L;
            var live = new AndroidX.Media3.Common.MediaItem.LiveConfiguration.Builder()
                .SetTargetOffsetMs(targetMs)!
                .SetMinOffsetMs(3_000L)!
                .SetMaxOffsetMs(targetMs + 15_000L)!
                .Build();
            builder.SetLiveConfiguration(live);
        }

        /// <summary>ExoPlayer attach only — policy decisions go through <see cref="AttachViaSession"/>.</summary>
        private void AttachEngine(string m3u8Url)
        {
            try
            {
                RunOnUiThread(() =>
                {
                    try
                    {
                        if (IsLifecycleClosing)
                        {
                            _logger?.LogInformation("[NativeVideoActivity] Closing - ignoring attach");
                            return;
                        }

                        if (_lifecycle == PlaybackLifecycle.Suspended)
                        {
                            // Paused on purpose: remember the stream and let resume re-attach the latest one,
                            // instead of re-adding the listener and starting a prepare nobody is watching.
                            _m3u8Url = m3u8Url;
                            _logger?.LogInformation("[NativeVideoActivity] Suspended - deferring attach to resume");
                            return;
                        }

                        if (_player == null)
                        {
                            _logger?.LogWarning("[NativeVideoActivity] Player null - cannot switch");
                            return;
                        }

                        // A real attach fetches the URL it was given. Drop a token redirect
                        // aimed at the playlist being replaced.
                        PlayingPlaylistRedirect.Clear();

                        if (!_anticipatingToken)
                        {
                            _isPreparing = true;
                            Interlocked.Exchange(ref _videoSeenGeneration, -1);
                            _drawnPicture.Reset();
                            _playerFaulted = false;
                            _statusTracker.Reset();
                            _transferMeter.Reset();
                        }
                        else
                        {
                            _session.NoteRefreshedPlayingUrl(m3u8Url);
                            _logger?.LogInformation("[LinkRefresh] Swapping to the next token while playback continues");
                        }

                        _m3u8Url = m3u8Url;
                        _logger?.LogInformation("{Message}", AttachLogMessages.RowAttach(
                            CurrentAttachGeneration, _switching, m3u8Url));
                        StartStatusWatchdog();
                        RefreshPlaybackStatus();

                        var dataSourceFactory = new AndroidX.Media3.DataSource.DefaultHttpDataSource.Factory();
                        try
                        {
                            var headers = BuildPlaybackRequestHeaders();
                            try
                            {
                                headers.TryGetValue("Referer", out var referer);
                                headers.TryGetValue("User-Agent", out var userAgent);
                                _logger?.LogInformation(
                                    "[NativeVideoActivity] Playing stream. m3u8={Url} Referer={Referer} UserAgent={UA}",
                                    AttachLogMessages.SourceOrUnknown(m3u8Url),
                                    LogRedaction.RedactUrls(referer ?? _refererUrl ?? string.Empty),
                                    userAgent ?? string.Empty);
                            }
                            catch (Exception ex) { LogIgnored("LogPlaybackHeaders", ex); }

                            var dohEnabled = true;
                            var vpnWanted = false;
                            try
                            {
                                var dnsPrefs = VardyParty.AppServiceProvider.ServiceProvider
                                    ?.GetService(typeof(VardyParty.Ports.IDnsPreferencesStore))
                                    as VardyParty.Ports.IDnsPreferencesStore;
                                if (dnsPrefs is not null)
                                    dohEnabled = dnsPrefs.LoadDnsOverHttpsFallbackEnabled();
                                var vpn = VardyParty.AppServiceProvider.ServiceProvider
                                    ?.GetService(typeof(VardyParty.Ports.IVpnCoordinator))
                                    as VardyParty.Ports.IVpnCoordinator;
                                vpnWanted = vpn?.WantsVpn == true;
                            }
                            catch (Exception ex) { LogIgnored("LoadDnsOverHttpsPreference", ex); }

                            var customFactory = new UnwrappingDataSourceFactory(
                                ManagedHttpDataSourceFactory.CreateForPlayback(headers, dohEnabled, vpnWanted),
                                _transferMeter,
                                DownloadOutcomeReporter(CurrentAttachGeneration),
                                CreatePlaylistReloadSession(m3u8Url));
                            var mediaSourceFactory = new AndroidX.Media3.ExoPlayer.Hls.HlsMediaSource.Factory(customFactory);
                            var headerBuilder = new AndroidX.Media3.Common.MediaItem.Builder();
                            headerBuilder.SetUri(m3u8Url);
                            headerBuilder.SetMimeType(AndroidX.Media3.Common.MimeTypes.ApplicationM3u8);
                            ApplyLiveBackoff(headerBuilder);
                            var headerItem = headerBuilder.Build()
                                ?? throw new InvalidOperationException("MediaItem.Build returned null.");
                            var headerSource = mediaSourceFactory.CreateMediaSource(headerItem)
                                ?? throw new InvalidOperationException("CreateMediaSource returned null.");
                            if (_player is not { } headerPlayer)
                                return;
                            headerPlayer.SetMediaSource(headerSource);
                            headerPlayer.Prepare();
                            headerPlayer.PlayWhenReady = true;
                            if (_playerListener != null)
                            {
                                headerPlayer.RemoveListener(_playerListener);
                                headerPlayer.AddListener(_playerListener);
                            }

                            _logger?.LogInformation(
                                "[NativeVideoActivity] Requested player to switch to {Url} (with header-injecting factory, liveOffset={Offset}s)",
                                AttachLogMessages.SourceOrUnknown(m3u8Url),
                                PlaybackPolicy.DesiredLiveOffsetSeconds);
                            return;
                        }
                        catch (Exception ex)
                        {
                            var vpn = VardyParty.AppServiceProvider.ServiceProvider
                                ?.GetService(typeof(VardyParty.Ports.IVpnCoordinator))
                                as VardyParty.Ports.IVpnCoordinator;
                            if (!VardyParty.Kernel.PlaybackSourcePolicy.AllowsPlatformFallback(vpn?.WantsVpn == true))
                                throw;

                            LogIgnored("HeaderInjectingFactory", ex);
                            try { dataSourceFactory.SetUserAgent("VardyParty/1.0"); } catch (Exception uaEx) { LogIgnored("SetUserAgent", uaEx); }
                        }

                        try
                        {
                            _logger?.LogInformation(
                                "[NativeVideoActivity] Playing stream (fallback factory). m3u8={Url} Referer={Referer} UserAgent={UA}",
                                AttachLogMessages.SourceOrUnknown(m3u8Url),
                                LogRedaction.RedactUrls(_refererUrl ?? string.Empty),
                                "VardyParty/1.0");
                        }
                        catch (Exception ex) { LogIgnored("LogFallbackPlaybackHeaders", ex); }

                        var fallbackBuilder = new AndroidX.Media3.Common.MediaItem.Builder();
                        fallbackBuilder.SetUri(m3u8Url);
                        fallbackBuilder.SetMimeType(AndroidX.Media3.Common.MimeTypes.ApplicationM3u8);
                        ApplyLiveBackoff(fallbackBuilder);
                        var fallbackItem = fallbackBuilder.Build()
                            ?? throw new InvalidOperationException("MediaItem.Build returned null.");
                        var mediaSource = new AndroidX.Media3.ExoPlayer.Hls.HlsMediaSource.Factory(new UnwrappingDataSourceFactory(dataSourceFactory, _transferMeter, DownloadOutcomeReporter(CurrentAttachGeneration), CreatePlaylistReloadSession(m3u8Url)))
                            .CreateMediaSource(fallbackItem)
                            ?? throw new InvalidOperationException("CreateMediaSource returned null.");

                        if (_player is not { } fallbackPlayer)
                            return;
                        fallbackPlayer.SetMediaSource(mediaSource);
                        fallbackPlayer.Prepare();
                        fallbackPlayer.PlayWhenReady = true;

                        if (_playerListener != null)
                        {
                            fallbackPlayer.RemoveListener(_playerListener);
                            fallbackPlayer.AddListener(_playerListener);
                        }

                        _logger?.LogInformation("[NativeVideoActivity] Requested player to switch to {Url}", AttachLogMessages.SourceOrUnknown(m3u8Url));
                    }
                    catch (Exception ex)
                    {
                        _isPreparing = false;
                        _logger?.LogError(ex, "[NativeVideoActivity] AttachEngine failed");
                        var generation = CurrentAttachGeneration;
                        var message = ex.Message;
                        _playerView?.Post(() => _engine.Raise(MediaEngineEvent.Error(generation, message)));
                    }
                });
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "[NativeVideoActivity] AttachEngine outer exception");
            }
        }

        private PlaylistReloadSession CreatePlaylistReloadSession(string? m3u8Url)
        {
            IPlaylistReloadRecoveryStrategy? strategy = null;
            try
            {
                strategy = VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(IPlaylistReloadRecoveryStrategy)) as IPlaylistReloadRecoveryStrategy;
            }
            catch { /* default strategy */ }
            var created = new PlaylistReloadSession(strategy, PlaylistReloadRowName.ForUrl(_switching, m3u8Url))
            {
                PlayedSegments = _session.PlayedSegments,
                StreamKey = PlaylistReloadRowName.KeyForUrl(_switching, m3u8Url)
            };
            _playlistReloadSession = created;
            _session.TrackPlaylistReload(created);
            return created;
        }
    }
}
#endif
