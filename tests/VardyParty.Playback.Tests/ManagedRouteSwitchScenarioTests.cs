using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Playback;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The 13 Dec problem, replayed on both routes. Row 13 is a master playlist whose variant and
/// audio playlists the engine fetches itself: from the home IP they never answer, through the
/// VPN exit they do. With the VPN routing playback the engine's fetches must ride the managed
/// client, so row 13 attaches and nothing leaves through the engine's own stack. With the VPN off
/// the old behaviour stays: row 13 fails inside its budget and Next carries on.
/// </summary>
public class ManagedRouteSwitchScenarioTests
{
    // Budget is only for the one attach that must time out (the hang). Generous is for every attach that
    // must be answered: no real budget can expire under them, so a loaded CI machine cannot turn them into timeouts.
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private const int Rows = 13;
    private const int ExitOnlyRow = 13;

    private static string Host(int row) => row == ExitOnlyRow ? "stream.fictional-exit-only.test" : $"edge{row}.fictional-lane.test";

    private static Uri Master(int row) => new($"https://{Host(row)}/live/oak{row}/index.m3u8");

    private sealed class Wire
    {
        /// <summary>Everything that goes out through the VPN exit (the managed client's handler).</summary>
        public ConcurrentBag<string> ThroughExit { get; } = [];

        /// <summary>Everything the engine's own stack sends: for the exit-only host it never answers.</summary>
        public ConcurrentBag<string> ThroughEngineStack { get; } = [];
    }

    private sealed class ExitHandler(Wire wire) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            wire.ThroughExit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n") });
        }
    }

    private sealed class Driver
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Wire _wire = new();
        private readonly bool _vpnActive;
        private readonly HashSet<int> _failedThisCycle = [];

        public Driver(bool vpnActive)
        {
            _vpnActive = vpnActive;
            Session = new PlaybackSessionController();
            Session.SetHealthyStreamCount(Rows);
        }

        public Wire Wire => _wire;
        public PlaybackSessionController Session { get; }
        public int Index { get; private set; } = 1;
        public int Playing { get; private set; }
        public List<int> Attached { get; } = [];
        public List<string> Log { get; } = [];
        public int Reverts { get; private set; }

        public async Task StartAsync()
        {
            Session.BeginAttach(Master(1).ToString());
            await AttachAsync(1);
        }

        public async Task NextAsync()
        {
            Assert.Contains(Session.Handle(MediaEngineEvent.UserNext()), e => e.Kind == PlaybackEffectKind.AdvanceToNext);
            var target = Index;
            do { target = target % Rows + 1; } while (_failedThisCycle.Contains(target));
            Index = target;
            Session.BeginAttach(Master(target).ToString(), usedCachedUrl: false, force: true);
            await AttachAsync(target);
        }

        private async Task AttachAsync(int row)
        {
            var generation = Session.Snapshot.AttachGeneration;
            var uri = Master(row);
            var decision = AdaptiveSourceRoutePolicy.Choose(_vpnActive);
            Log.Add(AttachLogMessages.Route(new AttachLogContext(generation, $"row{row}", string.Empty, row), decision));
            var fetcher = new ManagedPlaylistFetcher(new HttpClient(new ExitHandler(_wire)), context: new AttachLogContext(generation, $"row{row}", string.Empty, row), log: Log.Add);
            // Only the row that hangs on the engine stack (VPN off, exit-only host) must time out; it alone gets the short budget.
            var mustTimeOut = !_vpnActive && row == ExitOnlyRow;
            var pipeline = new PlaylistAttachPipeline<string>(null, null, mustTimeOut ? Budget : Generous, pollInterval: TimeSpan.FromMilliseconds(10));

            await _lock.WaitAsync();
            try
            {
                var outcome = await pipeline.CreateAsync(
                    uri,
                    null,
                    _ => Task.FromResult(new byte[] { 1 }),
                    async (_, token) =>
                    {
                        foreach (var playlist in new[] { "video1_stream.m3u8", "audio2_stream.m3u8" })
                        {
                            var rendition = new Uri(uri, playlist);
                            if (decision.IsManaged)
                            {
                                await fetcher.SendAsync(new ManagedFetchRequest("GET", rendition, []), token);
                            }
                            else
                            {
                                _wire.ThroughEngineStack.Add(rendition.Host);
                                if (rendition.Host == Host(ExitOnlyRow))
                                    await Task.Delay(Timeout.Infinite, token); // the home IP cannot reach this host
                            }
                        }

                        return uri.ToString();
                    },
                    CancellationToken.None,
                    () => generation != Session.Snapshot.AttachGeneration);

                if (outcome.Status == AdaptiveSourceCreateStatus.Created)
                {
                    Attached.Add(row);
                    Playing = row;
                    Session.Handle(MediaEngineEvent.Ready(generation));
                }
                else if (outcome.Status == AdaptiveSourceCreateStatus.TimedOut)
                {
                    _failedThisCycle.Add(row);
                    var effects = Session.Handle(MediaEngineEvent.Error(generation, $"Failed to start playback: Adaptive source failed: {PlaybackPolicy.ManifestCreationTimedOutMarker}"));
                    if (effects.Any(e => e.Kind == PlaybackEffectKind.RevertToLastGood))
                    {
                        Reverts++;
                        Index = Playing;
                    }
                }
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    [Fact]
    public async Task WithTheVpnRouting_TheExitOnlyRowAttaches_AndNothingLeavesThroughTheEngineStack()
    {
        // Arrange
        var driver = new Driver(vpnActive: true);
        await driver.StartAsync();

        // Act
        for (var i = 1; i < Rows; i++)
            await driver.NextAsync();
        await driver.NextAsync(); // wrap to 1

        // Assert
        Assert.Equal(Enumerable.Range(1, Rows).Append(1).ToList(), driver.Attached);
        Assert.Empty(driver.Wire.ThroughEngineStack);
        Assert.Contains(Host(ExitOnlyRow), driver.Wire.ThroughExit);
        Assert.Equal(0, driver.Reverts);
    }

    [Fact]
    public async Task WithTheVpnRouting_EveryPlaylistRequestOfEveryRowRodeTheExit()
    {
        // Arrange
        var driver = new Driver(vpnActive: true);
        await driver.StartAsync();

        // Act
        for (var i = 1; i < Rows; i++)
            await driver.NextAsync();

        // Assert — a variant and an audio playlist per attach, all through the one handler.
        Assert.Equal(Rows * 2, driver.Wire.ThroughExit.Count);
        Assert.Equal(2, driver.Wire.ThroughExit.Count(h => h == Host(ExitOnlyRow)));
    }

    [Fact]
    public async Task WithTheVpnOff_TheExitOnlyRowStillFailsInsideItsBudget_RevertsAndNextCarriesOn()
    {
        // Arrange
        var driver = new Driver(vpnActive: false);
        await driver.StartAsync();
        for (var i = 1; i < Rows - 1; i++)
            await driver.NextAsync();

        // Act
        await driver.NextAsync(); // 13: hangs on the engine stack
        var afterHang = driver.Playing;
        await driver.NextAsync(); // wraps to 1, 13 is skipped this cycle

        // Assert
        Assert.Equal(Rows - 1, afterHang);
        Assert.Equal(1, driver.Playing);
        Assert.Equal(1, driver.Reverts);
        Assert.Empty(driver.Wire.ThroughExit);
    }

    [Fact]
    public async Task EveryAttach_LogsWhichPathItTookAndWhy_WithoutAUrl()
    {
        // Arrange
        var vpn = new Driver(vpnActive: true);
        var off = new Driver(vpnActive: false);

        // Act
        await vpn.StartAsync();
        await vpn.NextAsync();
        await off.StartAsync();

        // Assert
        Assert.Contains(vpn.Log, l => l.StartsWith("AdaptiveSource route:", StringComparison.Ordinal) && l.Contains("path=managed reason=vpn-active", StringComparison.Ordinal));
        Assert.Contains(off.Log, l => l.StartsWith("AdaptiveSource route:", StringComparison.Ordinal) && l.Contains("path=engine reason=vpn-off", StringComparison.Ordinal));
        Assert.All(vpn.Log.Concat(off.Log), l =>
        {
            Assert.DoesNotContain("://", l, StringComparison.Ordinal);
            Assert.DoesNotContain("index.m3u8", l, StringComparison.Ordinal);
        });
    }
}
