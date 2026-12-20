using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VardyParty.Playback;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Jon's 13 Dec log, replayed: Next walks 1..13 and attaches each row; row 12 is a master
/// playlist whose variant playlists never answer (the engine's own fetch cannot reach the host).
/// Before the fix that attach held the switch lock and every later Next queued behind it. Now the
/// attach fails inside its budget, the session goes back to the playing row without reporting the
/// target, and Next carries on: 13, then the wrap to 1. A driver stands in for the Windows adapter
/// (one lock, one create per attach, controller events), over the real session controller.
/// </summary>
public class AttachSwitchSequenceScenarioTests
{
    // Short, so a hung row costs a test a third of a second. Tests that need a row to be slow-but-fine,
    // or that assert a press is NOT held up by a budget, use Generous: no real budget can expire
    // under them, so a loaded CI machine cannot turn them into timeouts or false passes.
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private enum Row { Ok, Hang, ParseFailure, Slow }

    private static string Url(int row) => $"https://edge{row}.fictional-lane.test/live/oak/index.m3u8";

    private sealed class Driver
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Dictionary<int, Row> _rows;
        // A hanging row gets the short budget (it must time out); every other row is answered, so no
        // real budget can expire under it and a loaded machine cannot turn it into a timeout.
        private readonly PlaylistAttachPipeline<string> _hangPipeline;
        private readonly PlaylistAttachPipeline<string> _answerPipeline;
        private readonly HashSet<int> _failedThisCycle = [];

        public Driver(int count, Dictionary<int, Row>? rows = null, TimeSpan? budget = null)
        {
            _hangPipeline = new(null, null, budget ?? Budget, pollInterval: TimeSpan.FromMilliseconds(10));
            _answerPipeline = new(null, null, budget ?? Generous, pollInterval: TimeSpan.FromMilliseconds(10));
            Count = count;
            _rows = rows ?? [];
            Session = new PlaybackSessionController();
            Session.SetHealthyStreamCount(count);
        }

        public int Count { get; }
        public PlaybackSessionController Session { get; }
        public int Index { get; private set; } = 1;
        public int Playing { get; private set; }
        public List<int> Attached { get; } = [];
        public List<IReadOnlyList<PlaybackEffect>> ErrorEffects { get; } = [];
        public int Reverts { get; private set; }

        public async Task StartAsync()
        {
            Session.BeginAttach(Url(1));
            await AttachAsync(1);
        }

        /// <summary>User presses Next: the next row that has not failed this cycle (wraps).</summary>
        public async Task NextAsync()
        {
            var effects = Session.Handle(MediaEngineEvent.UserNext());
            Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
            var target = Index;
            do { target = target % Count + 1; } while (_failedThisCycle.Contains(target));
            Index = target;
            Session.BeginAttach(Url(target), usedCachedUrl: false, force: true);
            await AttachAsync(target);
        }

        public Task NextWithoutWaitingAsync()
        {
            var effects = Session.Handle(MediaEngineEvent.UserNext());
            Assert.Contains(effects, e => e.Kind == PlaybackEffectKind.AdvanceToNext);
            var target = Index;
            do { target = target % Count + 1; } while (_failedThisCycle.Contains(target));
            Index = target;
            Session.BeginAttach(Url(target), usedCachedUrl: false, force: true);
            return AttachAsync(target);
        }

        private async Task AttachAsync(int row)
        {
            var generation = Session.Snapshot.AttachGeneration;
            await _lock.WaitAsync();
            try
            {
                var outcome = await (_rows.GetValueOrDefault(row) == Row.Hang ? _hangPipeline : _answerPipeline).CreateAsync(
                    new Uri(Url(row)),
                    null,
                    _ => Task.FromResult(new byte[] { 1 }),
                    async (_, token) =>
                    {
                        switch (_rows.GetValueOrDefault(row))
                        {
                            case Row.Hang:
                                await Task.Delay(Timeout.Infinite, token);
                                break;
                            case Row.ParseFailure:
                                throw new InvalidOperationException("Adaptive source failed: ManifestParseFailure");
                            case Row.Slow:
                                await Task.Delay(120, token);
                                break;
                        }

                        return Url(row);
                    },
                    CancellationToken.None,
                    () => generation != Session.Snapshot.AttachGeneration);

                switch (outcome.Status)
                {
                    case AdaptiveSourceCreateStatus.Created:
                        Attached.Add(row);
                        Playing = row;
                        Session.Handle(MediaEngineEvent.Ready(generation));
                        break;
                    case AdaptiveSourceCreateStatus.Cancelled:
                        break; // a newer switch owns the player
                    default:
                        var message = outcome.Status == AdaptiveSourceCreateStatus.TimedOut
                            ? $"Failed to start playback: Adaptive source failed: {PlaybackPolicy.ManifestCreationTimedOutMarker}"
                            : $"Failed to start playback: {outcome.Error!.Message}";
                        _failedThisCycle.Add(row);
                        var effects = Session.Handle(MediaEngineEvent.Error(generation, message));
                        ErrorEffects.Add(effects);
                        var revert = effects.FirstOrDefault(e => e.Kind == PlaybackEffectKind.RevertToLastGood);
                        if (revert is not null)
                        {
                            Reverts++;
                            Index = Playing; // the pool index goes back to the playing row
                        }

                        break;
                }
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    [Fact]
    public async Task Next_AcrossTwelveRows_WithACookieGatedMasterInTheMiddle_EveryRowAttaches()
    {
        // Arrange
        var driver = new Driver(12);
        await driver.StartAsync();

        // Act
        for (var i = 0; i < 11; i++)
            await driver.NextAsync();

        // Assert
        Assert.Equal(Enumerable.Range(1, 12).ToList(), driver.Attached);
        Assert.Equal(12, driver.Playing);
    }

    [Fact]
    public async Task Next_WhenRowTwelveHangs_RevertsWithinTheBudget_AndThirteenAndTheWrapStillAttach()
    {
        // Arrange — rows 1..13, row 12 never builds its source.
        var driver = new Driver(13, new Dictionary<int, Row> { [12] = Row.Hang });
        await driver.StartAsync();
        for (var i = 0; i < 10; i++)
            await driver.NextAsync();
        Assert.Equal(11, driver.Playing);

        // Act
        var clock = Stopwatch.StartNew();
        await driver.NextAsync(); // -> 12 hangs, then reverts
        var hangTook = clock.Elapsed;
        var afterHang = driver.Playing;
        await driver.NextAsync(); // -> 13
        var thirteen = driver.Playing;
        await driver.NextAsync(); // -> wraps to 1
        var wrapped = driver.Playing;
        await driver.NextAsync(); // -> 2 (12 is skipped this cycle)
        var afterWrap = driver.Playing;

        // Assert
        Assert.True(hangTook < Budget + TimeSpan.FromSeconds(5), $"the hung attach took {hangTook}");
        Assert.Equal(11, afterHang);
        Assert.Equal(13, thirteen);
        Assert.Equal(1, wrapped);
        Assert.Equal(2, afterWrap);
        Assert.DoesNotContain(12, driver.Attached);
        Assert.Equal(1, driver.Reverts);
    }

    [Fact]
    public async Task Next_WhenRowTwelveHangs_TheTargetIsRevertedNotReportedNorRemoved_AndNoFreshPlayIsTried()
    {
        // Arrange
        var driver = new Driver(13, new Dictionary<int, Row> { [12] = Row.Hang });
        await driver.StartAsync();
        for (var i = 0; i < 11; i++)
            await driver.NextAsync();

        // Act
        var effects = Assert.Single(driver.ErrorEffects);

        // Assert
        var revert = Assert.Single(effects, e => e.Kind == PlaybackEffectKind.RevertToLastGood);
        Assert.Equal(Url(11), revert.Url);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.ReportFailed or PlaybackEffectKind.RemoveCurrentFromPool);
        Assert.DoesNotContain(effects, e => e.Kind is PlaybackEffectKind.RetryFreshResolve or PlaybackEffectKind.Attach);
    }

    [Fact]
    public async Task Next_WhenAMasterRowFailsToParse_RevertsAndTheNextPressStillAttaches()
    {
        // Arrange — the old failure shape, kept working: ManifestParseFailure on row 3.
        var driver = new Driver(5, new Dictionary<int, Row> { [3] = Row.ParseFailure });
        await driver.StartAsync();
        await driver.NextAsync(); // 2

        // Act
        await driver.NextAsync(); // 3 fails
        var afterFailure = driver.Playing;
        await driver.NextAsync(); // 4

        // Assert
        Assert.Equal(2, afterFailure);
        Assert.Equal(4, driver.Playing);
        Assert.Equal(new[] { 1, 2, 4 }, driver.Attached);
    }

    [Fact]
    public async Task Next_WhenSeveralRowsHangInARow_EachFailsInsideItsOwnBudget_AndTheLaterRowAttaches()
    {
        // Arrange
        var driver = new Driver(6, new Dictionary<int, Row> { [2] = Row.Hang, [3] = Row.Hang, [4] = Row.Hang });
        await driver.StartAsync();

        // Act
        var clock = Stopwatch.StartNew();
        await driver.NextAsync();
        await driver.NextAsync();
        await driver.NextAsync();
        await driver.NextAsync();

        // Assert
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(5, driver.Playing);
        Assert.Equal(3, driver.Reverts);
    }

    [Fact]
    public async Task Next_PressedAgainDuringAHang_AbandonsTheHungAttachAndAttachesTheNextRowAtOnce()
    {
        // Arrange — rapid presses: the second one must not wait out the first one's budget.
        var driver = new Driver(6, new Dictionary<int, Row> { [2] = Row.Hang }, Generous);
        await driver.StartAsync();
        var clock = Stopwatch.StartNew();

        // Act
        var first = driver.NextWithoutWaitingAsync(); // 2: hangs
        await Task.Delay(40);
        var second = driver.NextWithoutWaitingAsync(); // 3
        await Task.WhenAll(first, second);

        // Assert
        Assert.Equal(3, driver.Playing);
        Assert.Equal(new[] { 1, 3 }, driver.Attached);
        // The hung row's budget is 30 s: finishing well inside it proves the press abandoned the hang.
        Assert.True(clock.Elapsed < Generous / 3, $"the second press waited {clock.Elapsed}");
    }

    [Fact]
    public async Task Next_RapidPressesAcrossHealthyRows_EndOnTheLastRowPressed()
    {
        // Arrange
        var driver = new Driver(8, Enumerable.Range(2, 6).ToDictionary(r => r, _ => Row.Slow), Generous);
        await driver.StartAsync();

        // Act
        var presses = Enumerable.Range(0, 6).Select(_ => driver.NextWithoutWaitingAsync()).ToList();
        await Task.WhenAll(presses);

        // Assert
        Assert.Equal(7, driver.Playing);
        Assert.Equal(driver.Attached.OrderBy(x => x).ToList(), driver.Attached.ToList());
    }

    [Fact]
    public async Task Next_NeverAttachesTheSameUrlTwiceInARow_NoRepeatedFootage()
    {
        // Arrange
        var driver = new Driver(13, new Dictionary<int, Row> { [12] = Row.Hang });
        await driver.StartAsync();

        // Act
        for (var i = 0; i < 16; i++)
            await driver.NextAsync();

        // Assert
        for (var i = 1; i < driver.Attached.Count; i++)
            Assert.NotEqual(driver.Attached[i - 1], driver.Attached[i]);
    }

    [Fact]
    public async Task SwitchLock_AHangingCreate_ReleasesItWithinTheBudget_SoTheWaitingSwitchRuns()
    {
        // Arrange — the Windows shape: one lock held across the create.
        var gate = new SemaphoreSlim(1, 1);
        var pipeline = new PlaylistAttachPipeline<string>(null, null, Budget, pollInterval: TimeSpan.FromMilliseconds(10));
        var never = new TaskCompletionSource<string>();
        var clock = Stopwatch.StartNew();

        async Task<AdaptiveSourceCreateStatus> AttachAsync(Task<string> source)
        {
            await gate.WaitAsync();
            try
            {
                return (await pipeline.CreateAsync(new Uri(Url(1)), null, _ => Task.FromResult(new byte[1]), (_, _) => source, CancellationToken.None)).Status;
            }
            finally
            {
                gate.Release();
            }
        }

        // Act
        var hung = AttachAsync(never.Task);
        await Task.Delay(30);
        var waiting = AttachAsync(Task.FromResult("next"));
        var statuses = await Task.WhenAll(hung, waiting);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, statuses[0]);
        Assert.Equal(AdaptiveSourceCreateStatus.Created, statuses[1]);
        Assert.True(clock.Elapsed < Budget + TimeSpan.FromSeconds(5));
        Assert.Equal(1, gate.CurrentCount);
    }
}