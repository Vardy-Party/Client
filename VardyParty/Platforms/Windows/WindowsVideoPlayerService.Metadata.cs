using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Presentation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Storage.Streams;

namespace VardyParty.Platforms.Windows
{
    public partial class WindowsVideoPlayerService
    {
        private void ExtractVideoMetadata(MediaPlaybackItem mediaItem, MediaPlayer player)
        {
            try
            {
                var metrics = new PlaybackMetrics();
                int? encodingKbps = null;

                // Get actual playback resolution from the session (not encoding properties)
                // For HLS adaptive streams, encoding properties return max variant, not actual playing resolution
                uint actualWidth = 0;
                uint actualHeight = 0;

                try
                {
                    // Get from the media player's playback session for accurate current resolution
                    if (player?.PlaybackSession != null)
                    {
                        actualWidth = player.PlaybackSession.NaturalVideoWidth;
                        actualHeight = player.PlaybackSession.NaturalVideoHeight;
                    }
                }
                catch (Exception ex)
                {
                    LogIgnored("ReadPlaybackSessionSize", ex);
                }

                if (mediaItem.VideoTracks.Count > 0)
                {
                    var videoTrack = mediaItem.VideoTracks[0];
                    var videoProps = videoTrack.GetEncodingProperties();

                    // Extract resolution - prefer PlaybackSession over encoding properties for HLS
                    if (actualWidth > 0 && actualHeight > 0)
                    {
                        metrics.Resolution = ((int)actualWidth, (int)actualHeight);
                        _logger.LogInformation("Resolution from PlaybackSession: {Width}x{Height}", actualWidth, actualHeight);
                    }
                    else if (videoProps.Width > 0 && videoProps.Height > 0)
                    {
                        metrics.Resolution = ((int)videoProps.Width, (int)videoProps.Height);
                        _logger.LogInformation(
                            "Resolution from encoding properties: {Width}x{Height} (may be max variant, not actual)",
                            videoProps.Width,
                            videoProps.Height);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Resolution not available (Session: {SessionWidth}x{SessionHeight}, Props: {PropWidth}x{PropHeight})",
                            actualWidth,
                            actualHeight,
                            videoProps.Width,
                            videoProps.Height);
                    }

                    // Extract framerate - often unavailable for HLS streams
                    if (videoProps.FrameRate.Numerator > 0 && videoProps.FrameRate.Denominator > 0)
                    {
                        var fps = (int)(videoProps.FrameRate.Numerator / (double)videoProps.FrameRate.Denominator);
                        if (fps > 0)
                        {
                            metrics.Framerate = fps;
                            _logger.LogInformation(
                                "Framerate: {Fps} fps ({Numerator}/{Denominator})",
                                fps,
                                videoProps.FrameRate.Numerator,
                                videoProps.FrameRate.Denominator);
                        }
                        else
                        {
                            _logger.LogInformation(
                                "Framerate calculation resulted in 0 ({Numerator}/{Denominator})",
                                videoProps.FrameRate.Numerator,
                                videoProps.FrameRate.Denominator);
                        }
                    }
                    else
                    {
                        _logger.LogInformation("Framerate not available from encoding properties (expected for HLS adaptive streams)");
                    }

                    // Encoding bitrate is the last-resort source; typically 0 for HLS.
                    if (videoProps.Bitrate > 0)
                    {
                        encodingKbps = (int)(videoProps.Bitrate / 1000);
                        _logger.LogInformation("Bitrate from encoding properties: {BitrateKbps} kbps", encodingKbps);
                    }
                    else
                    {
                        _logger.LogInformation("Bitrate not in encoding properties (will use transfer meter / AdaptiveMediaSource)");
                    }

                    metrics.VideoCodec = PlayerOverlayFormatter.MapCodecToFriendlyName(videoProps.Subtype)
                        ?? videoProps.Subtype;
                }

                if (mediaItem.AudioTracks.Count > 0)
                {
                    var audioProps = mediaItem.AudioTracks[0].GetEncodingProperties();
                    metrics.AudioCodec = PlayerOverlayFormatter.MapCodecToFriendlyName(audioProps.Subtype)
                        ?? audioProps.Subtype;
                }

                _currentMetrics = metrics;
                _encodingBitrateKbps = encodingKbps;
                UpdateBitrateFromAdaptiveSource(mediaItem);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract video metadata");
            }
        }

        /// <summary>
        /// Re-resolve <see cref="PlaybackMetrics.BitrateKbps"/> on every call so health samples
        /// follow the transfer meter's rolling average instead of keeping the startup window.
        /// </summary>
        private void UpdateBitrateFromAdaptiveSource(MediaPlaybackItem? mediaItem)
        {
            if (_currentMetrics == null)
                return;

            var ams = (mediaItem?.Source as MediaSource)?.AdaptiveMediaSource;
            _currentMetrics.BitrateKbps = ResolveBitrateKbps(ams, _activeTransferMeter);
            _logger.LogDebug("Resolved bitrate: {BitrateKbps} kbps", _currentMetrics.BitrateKbps);
        }

        /// <summary>The one bitrate both the video-info overlay and health report.</summary>
        internal int? ResolveBitrateKbps(AdaptiveMediaSource? ams, PlaybackTransferMeter? meter) =>
            MeasuredBitrate.ResolveKbps(
                _encodingBitrateKbps,
                ams?.CurrentDownloadBitrate ?? 0,
                meter?.BitrateKbps);


        private static void ApplyManagedPlaybackHeaders(
            HttpRequestMessage request,
            string refererUrl,
            IReadOnlyDictionary<string, string>? requestHeaders = null)
        {
            foreach (var (name, value) in ResolvePlaybackHeaders(refererUrl, requestHeaders))
                request.Headers.TryAddWithoutValidation(name, value);
        }

        private static void ApplyResourceByteRange(
            HttpRequestMessage request,
            AdaptiveMediaSourceDownloadRequestedEventArgs args)
        {
            if (args.ResourceByteRangeOffset is not ulong offset)
                return;

            var end = args.ResourceByteRangeLength is ulong length && length > 0
                ? offset + length - 1
                : (ulong?)null;
            request.Headers.Range = end is ulong last
                ? new RangeHeaderValue((long)offset, (long)last)
                : new RangeHeaderValue((long)offset, null);
        }

        private static string ResolvePlaybackMediaType(
            System.Net.Http.Headers.MediaTypeHeaderValue? contentType,
            string path,
            AdaptiveMediaSourceResourceType resourceType) =>
            PlaybackContentTypes.Resolve(
                contentType?.MediaType,
                path,
                ToPlaybackResourceKind(resourceType));

        private static PlaybackResourceKind ToPlaybackResourceKind(AdaptiveMediaSourceResourceType resourceType) =>
            resourceType switch
            {
                AdaptiveMediaSourceResourceType.Manifest => PlaybackResourceKind.Manifest,
                AdaptiveMediaSourceResourceType.MediaSegment => PlaybackResourceKind.MediaSegment,
                AdaptiveMediaSourceResourceType.InitializationSegment => PlaybackResourceKind.InitializationSegment,
                _ => PlaybackResourceKind.Other
            };

        /// <summary>
        /// Copy the body into a WinRT stream Media Foundation can read.
        /// Disposing <see cref="WindowsRuntimeStreamExtensions.AsStreamForWrite"/> closes the
        /// underlying stream, so the writer is detached before it is disposed and Seek can rewind.
        /// The caller roots the returned stream for the life of the adaptive source.
        /// </summary>
        private static async Task<InMemoryRandomAccessStream> CopyToRandomAccessStreamAsync(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return await CopyToRandomAccessStreamAsync(bytes).ConfigureAwait(false);
        }

        private static async Task<InMemoryRandomAccessStream> CopyToRandomAccessStreamAsync(byte[] bytes)
        {
            var winrtStream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(winrtStream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }

            winrtStream.Seek(0);
            return winrtStream;
        }

        private static int StatusCodeFromDownloadException(Exception ex)
        {
            if (ex is HttpRequestException { StatusCode: HttpStatusCode code })
                return (int)code;

            var msg = ex.Message ?? string.Empty;
            if (msg.Contains("404", StringComparison.Ordinal)) return 404;
            if (msg.Contains("502", StringComparison.Ordinal)) return 502;
            if (msg.Contains("503", StringComparison.Ordinal)) return 503;
            if (msg.Contains("403", StringComparison.Ordinal)) return 403;
            if (msg.Contains("401", StringComparison.Ordinal)) return 401;
            if (msg.Contains("500", StringComparison.Ordinal)) return 500;
            return 0;
        }

        private async Task<(AdaptiveMediaSourceCreationResult Result, InMemoryRandomAccessStream? ManifestStream)> CreateAdaptiveMediaSourceAsync(
            HttpClient http,
            Uri manifestUri,
            string refererUrl,
            IReadOnlyDictionary<string, string>? requestHeaders,
            CancellationToken cancellationToken,
            Func<byte[], byte[]>? transformManifest = null,
            Func<bool>? isStale = null,
            AttachLogContext? logContext = null,
            TimeSpan? createTimeout = null)
        {
            // AdaptiveMediaSource downloads the variant and audio playlists of a master playlist
            // itself, with WinRT networking: no managed client, so none of its cookies (a host that
            // gates them behind a session cookie answered 401 -> ManifestParseFailure), and no
            // timeout (a host this machine cannot reach directly, while the managed client reaches
            // it through the VPN exit, never answered and held the switch lock, so every later Next
            // queued behind it). The pipeline seeds the cookies first and bounds the whole create.
            //
            // While the VPN carries playback traffic nothing for a stream may leave through another
            // stack, so the engine is given an HTTP client whose filter answers every request with
            // the managed client (VPN, shared jar). Cookie seeding is then unnecessary. With the VPN
            // off the engine keeps its own stack and the seeded cookies.
            var contentType = string.Empty;
            var vpnTransport = _services.GetService(typeof(VardyParty.Hosting.IVpnClientTransport)) as VardyParty.Hosting.IVpnClientTransport;
            var vpnWanted = (_services.GetService(typeof(VardyParty.Ports.IVpnCoordinator)) as VardyParty.Ports.IVpnCoordinator)?.WantsVpn == true;
            var route = AdaptiveSourceRoutePolicy.Choose(vpnTransport?.IsActive, vpnWanted);
            var logContextOrUnknown = logContext ?? AttachLogContext.Unknown(0);
            _logger.LogInformation("{Message}", AttachLogMessages.Route(logContextOrUnknown, route));
            var fetcher = route.IsManaged
                ? new ManagedPlaylistFetcher(
                    http,
                    request => ApplyManagedPlaybackHeaders(request, refererUrl, requestHeaders),
                    message => _logger.LogInformation("{Message}", message),
                    logContextOrUnknown)
                : null;
            var pipeline = new PlaylistAttachPipeline<(AdaptiveMediaSourceCreationResult Result, InMemoryRandomAccessStream? ManifestStream)>(
                route.IsManaged ? null : new WinRtPlaylistCookieStore(),
                uri => (_services.GetService(typeof(VardyParty.Hosting.PlaybackCookieJar)) as VardyParty.Hosting.PlaybackCookieJar)
                    ?.Container.GetCookies(uri).Cast<Cookie>().ToList(),
                createTimeout ?? PlaybackPolicy.AdaptiveSourceCreateTimeout,
                // Finished after the attach gave up: nothing will use it.
                late => ReleaseAdaptiveSource(late.Result.MediaSource, late.ManifestStream),
                (level, message) =>
                {
                    if (level == AttachLogLevel.Warning)
                        _logger.LogWarning("{Message}", message);
                    else
                        _logger.LogInformation("{Message}", message);
                },
                context: logContext);

            var outcome = await pipeline.CreateAsync(
                manifestUri,
                requestHeaders,
                async token =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, manifestUri);
                    ApplyManagedPlaybackHeaders(request, refererUrl, requestHeaders);
                    using var response = await http.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        token);
                    response.EnsureSuccessStatusCode();

                    contentType = ResolvePlaybackMediaType(
                        response.Content.Headers.ContentType,
                        manifestUri.AbsolutePath,
                        AdaptiveMediaSourceResourceType.Manifest);
                    var manifestBytes = await response.Content.ReadAsByteArrayAsync(token);
                    return transformManifest is null ? manifestBytes : transformManifest(manifestBytes);
                },
                async (manifestBytes, token) =>
                {
                    InMemoryRandomAccessStream? manifestStream = await CopyToRandomAccessStreamAsync(manifestBytes);
                    try
                    {
                        var streamResult = fetcher is null
                            ? await AdaptiveMediaSource.CreateFromStreamAsync(
                                manifestStream,
                                manifestUri,
                                contentType).AsTask(token)
                            : await AdaptiveMediaSource.CreateFromStreamAsync(
                                manifestStream,
                                manifestUri,
                                contentType,
                                new global::Windows.Web.Http.HttpClient(new ManagedAdaptiveHttpFilter(fetcher))).AsTask(token);
                        if (streamResult.Status == AdaptiveMediaSourceCreationStatus.Success && streamResult.MediaSource != null)
                        {
                            ConfigureAdaptiveLiveTolerance(streamResult.MediaSource);
                            var rooted = manifestStream;
                            manifestStream = null;
                            return (streamResult, rooted);
                        }

                        // Host and short hash only: the manifest URL carries the stream's token.
                        _logger.LogWarning(
                            "{Message}",
                            AttachLogMessages.CreateStatus(logContextOrUnknown, manifestUri, streamResult.Status.ToString()));
                        return (streamResult, (InMemoryRandomAccessStream?)null);
                    }
                    finally
                    {
                        if (manifestStream != null)
                        {
                            try { manifestStream.Dispose(); } catch { }
                        }
                    }
                },
                cancellationToken,
                isStale);

            if (fetcher is not null)
                _logger.LogInformation("{Message}", AttachLogMessages.ManagedRouteSummary(logContextOrUnknown, fetcher.Served, fetcher.Failed));

            switch (outcome.Status)
            {
                case AdaptiveSourceCreateStatus.Created:
                    return outcome.Value;
                case AdaptiveSourceCreateStatus.Cancelled:
                    throw new OperationCanceledException(cancellationToken);
                case AdaptiveSourceCreateStatus.TimedOut:
                    throw new InvalidOperationException($"Adaptive source failed: {PlaybackPolicy.ManifestCreationTimedOutMarker}");
                default:
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(outcome.Error!).Throw();
                    throw new InvalidOperationException("unreachable");
            }
        }

        /// <summary>
        /// Releases a source nothing will use (a late create, or an attach that went stale after the
        /// create finished): the manifest stream, and the <see cref="AdaptiveMediaSource"/>. The
        /// source is a WinRT <c>IClosable</c> (projected as <see cref="IDisposable"/>); closing it
        /// drops its WinRT <c>HttpClient</c> and the managed filter. Never call it for a source
        /// that has been handed to the player.
        /// </summary>
        private static void ReleaseAdaptiveSource(AdaptiveMediaSource? source, InMemoryRandomAccessStream? manifestStream)
        {
            try { manifestStream?.Dispose(); } catch { }
            try { (source as IDisposable)?.Dispose(); } catch { }
        }

        /// <summary>Row headers win; User-Agent, Referer and Origin fill the gaps (shared rule).</summary>
        private static IEnumerable<KeyValuePair<string, string>> ResolvePlaybackHeaders(
            string refererUrl,
            IReadOnlyDictionary<string, string>? requestHeaders)
            => PlaybackRequestHeaders.Resolve(refererUrl, requestHeaders);

        /// <summary>
        /// Back off from the live edge so brief rebuffers are less likely to stall/fail
        /// (Android: larger LoadControl; Linux: --network-caching).
        /// </summary>
        private static void ConfigureAdaptiveLiveTolerance(AdaptiveMediaSource ams)
        {
            try
            {
                var desired = TimeSpan.FromSeconds(PlaybackPolicy.DesiredLiveOffsetSeconds);
                try
                {
                    var min = ams.MinLiveOffset;
                    if (min is TimeSpan minOffset && minOffset > TimeSpan.Zero && desired < minOffset)
                        desired = minOffset;
                }
                catch
                {
                    // MinLiveOffset may throw if not applicable yet.
                }

                ams.DesiredLiveOffset = desired;
            }
            catch
            {
                // DesiredLiveOffset is best-effort; some manifests reject the value.
            }
        }
    }
}
