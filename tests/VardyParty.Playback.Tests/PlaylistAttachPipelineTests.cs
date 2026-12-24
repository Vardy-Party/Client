using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// The create half of a Windows attach: fetch the master, seed the engine's cookie store,
/// build the source, under one budget. Whatever fails or hangs, the call returns.
/// </summary>
public class PlaylistAttachPipelineTests
{
    private static readonly Uri Manifest = new("https://stream.fictional-gate.test/live/oak/index.m3u8");
    // Budget is for tests that expect a timeout. Generous is for the ones that expect an answer:
    // no real budget can expire under them, so a loaded CI machine cannot turn them into timeouts.
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private const string SecretValue = "top-secret-session-value";

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _events = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log = new();

    private Mock<IPlaylistCookieStore> RecordingStore()
    {
        var store = _fixture.GetMock<IPlaylistCookieStore>();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Callback<PlaybackCookieSeed>(s => _events.Enqueue($"seed:{s.Name}"));
        return store;
    }

    private static IEnumerable<Cookie> OneCookie(Uri _) => [new Cookie("hlsSession", SecretValue, "/", "stream.fictional-gate.test")];

    private PlaylistAttachPipeline<string> Pipeline(
        IPlaylistCookieStore? store,
        Func<Uri, IEnumerable<Cookie>?>? jar = null,
        Action<string>? disposeLate = null,
        TimeSpan? budget = null)
        => new(store, jar, budget ?? Budget, disposeLate, (_, message) => _log.Enqueue(message), Poll);

    private Task<AdaptiveSourceCreateOutcome<string>> Create(
        PlaylistAttachPipeline<string> pipeline,
        Func<CancellationToken, Task<byte[]>>? fetch = null,
        Func<byte[], CancellationToken, Task<string>>? create = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default,
        Func<bool>? isStale = null)
        => pipeline.CreateAsync(
            Manifest,
            headers,
            fetch ?? (_ => { _events.Enqueue("fetch"); return Task.FromResult(new byte[] { 1, 2, 3 }); }),
            create ?? ((bytes, _) => { _events.Enqueue("create"); return Task.FromResult($"source:{bytes.Length}"); }),
            cancellationToken,
            isStale);

    [Fact]
    public async Task CreateAsync_FetchesThenSeedsThenBuildsTheSource_InThatOrder()
    {
        // Arrange
        var store = RecordingStore();

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie, budget: Generous));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.Equal("source:3", outcome.Value);
        Assert.Equal(new[] { "fetch", "seed:hlsSession", "create" }, _events);
    }

    [Fact]
    public async Task CreateAsync_AskTheJarForTheManifestUrlAfterTheFetch()
    {
        // Arrange
        var store = RecordingStore();
        Uri? asked = null;
        var fetched = false;
        var askedAfterFetch = false;

        // Act
        await Create(
            Pipeline(store.Object, uri => { asked = uri; askedAfterFetch = fetched; return []; }, budget: Generous),
            fetch: _ => { fetched = true; return Task.FromResult(new byte[1]); });

        // Assert
        Assert.Equal(Manifest, asked);
        Assert.True(askedAfterFetch);
    }

    [Fact]
    public async Task CreateAsync_NeverPutsACookieValueInTheLog()
    {
        // Arrange
        var store = RecordingStore();
        var headers = new Dictionary<string, string> { ["Cookie"] = $"rowcookie={SecretValue}" };

        // Act
        await Create(Pipeline(store.Object, OneCookie, budget: Generous), headers: headers);

        // Assert
        Assert.NotEmpty(_log);
        Assert.DoesNotContain(_log, line => line.Contains(SecretValue, StringComparison.Ordinal));
        Assert.Contains(_log, line => line.Contains("stream.fictional-gate.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_WhenTheStoreRefusesEveryCookie_StillBuildsTheSource()
    {
        // Arrange
        var store = _fixture.GetMock<IPlaylistCookieStore>();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Throws(new InvalidOperationException("refused"));

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie, budget: Generous));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.Contains(_log, line => line.Contains("refused=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_WhenTheJarThrows_StillBuildsTheSource()
    {
        // Arrange
        var store = RecordingStore();

        // Act
        var outcome = await Create(Pipeline(store.Object, _ => throw new InvalidOperationException("jar disposed"), budget: Generous));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
    }

    [Fact]
    public async Task CreateAsync_WithoutAStore_StillBuildsTheSource()
    {
        // Arrange

        // Act
        var outcome = await Create(Pipeline(null, OneCookie, budget: Generous));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
        Assert.DoesNotContain(_log, line => line.StartsWith("Seeded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_WhenTheMasterFetchFails_FaultsWithoutSeedingOrBuilding()
    {
        // Arrange
        var store = RecordingStore();
        var failure = new HttpRequestException("503");

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie, budget: Generous), fetch: _ => Task.FromException<byte[]>(failure));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Faulted, outcome.Status);
        Assert.Same(failure, outcome.Error);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task CreateAsync_WhenTheEngineRejectsTheManifest_FaultsWithThatError()
    {
        // Arrange
        var store = RecordingStore();
        var failure = new InvalidOperationException("Adaptive source failed: ManifestParseFailure");

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie, budget: Generous), create: (_, _) => Task.FromException<string>(failure));

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Faulted, outcome.Status);
        Assert.Contains("ManifestParseFailure", outcome.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "fetch", "seed:hlsSession" }, _events);
    }

    [Fact]
    public async Task CreateAsync_WhenTheMasterFetchNeverAnswers_TimesOut()
    {
        // Arrange — the Media client has an infinite timeout, so the budget is the only bound.
        var store = RecordingStore();

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie), fetch: _ => new TaskCompletionSource<byte[]>().Task);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.Empty(_events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)] // seeding alone outlasts the budget, as it can on a loaded CI machine (Client#307)
    public async Task CreateAsync_WhenTheEngineNeverBuildsTheSource_TimesOutAfterSeeding(int seedDelayMs)
    {
        // Arrange — the AdaptiveMediaSource case: variant playlists never answer.
        var store = RecordingStore();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Callback<PlaybackCookieSeed>(s =>
        {
            Thread.Sleep(seedDelayMs);
            _events.Enqueue($"seed:{s.Name}");
        });
        using var engineAsked = new ManualResetEventSlim();
        var staleChecks = 0;

        // The budget is read after the staleness check, so holding the second and later checks until the
        // engine has been asked stops the timeout racing the seed. The first check runs before any work starts.
        bool HoldUntilEngineAsked()
        {
            if (Interlocked.Increment(ref staleChecks) > 1)
                engineAsked.Wait(Generous);
            return false;
        }

        // Act
        var outcome = await Create(
            Pipeline(store.Object, OneCookie),
            create: (_, _) =>
            {
                _events.Enqueue("create");
                engineAsked.Set();
                return new TaskCompletionSource<string>().Task;
            },
            isStale: HoldUntilEngineAsked);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.Equal(new[] { "fetch", "seed:hlsSession", "create" }, _events);
    }

    [Fact]
    public async Task CreateAsync_WhenTheCookieStoreBlocks_TimesOutInsteadOfHangingTheAttach()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        var store = _fixture.GetMock<IPlaylistCookieStore>();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Callback(() => release.Wait(TimeSpan.FromSeconds(5)));

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie));
        release.Set();

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
    }

    [Fact]
    public async Task CreateAsync_WhenTheCallerCancelsDuringTheHang_ReturnsCancelled()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var store = RecordingStore();

        // Act
        var pending = Create(
            Pipeline(store.Object, OneCookie, budget: Generous),
            create: (_, _) => new TaskCompletionSource<string>().Task,
            cancellationToken: cts.Token);
        cts.CancelAfter(40);
        var outcome = await pending;

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Cancelled, outcome.Status);
    }

    [Fact]
    public async Task CreateAsync_WhenTheSourceArrivesAfterTheTimeout_IsDisposedNotLeaked()
    {
        // Arrange
        var store = RecordingStore();
        var late = new TaskCompletionSource<string>();
        var disposed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var outcome = await Create(Pipeline(store.Object, OneCookie, disposeLate: disposed.SetResult), create: (_, _) => late.Task);
        late.SetResult("late-source");

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, outcome.Status);
        Assert.Equal("late-source", await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CreateAsync_AnEarlierHangDoesNotStopTheNextCreate()
    {
        // Arrange
        var store = RecordingStore();
        // The hang must time out, so it gets the short budget; the create after it must be answered, so it gets
        // the generous one. Both share the cookie store the hang touched.
        var hangingPipeline = Pipeline(store.Object, OneCookie);
        var answeringPipeline = Pipeline(store.Object, OneCookie, budget: Generous);

        // Act
        var hung = await Create(hangingPipeline, create: (_, _) => new TaskCompletionSource<string>().Task);
        var next = await Create(answeringPipeline);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.TimedOut, hung.Status);
        Assert.Equal(AdaptiveSourceCreateStatus.Created, next.Status);
    }

    [Fact]
    public async Task CreateAsync_ConcurrentCreatesSeedAndBuildIndependently()
    {
        // Arrange
        var store = RecordingStore();
        var pipeline = Pipeline(store.Object, OneCookie, budget: Generous);

        // Act
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Create(pipeline)));

        // Assert
        Assert.All(outcomes, o => Assert.Equal(AdaptiveSourceCreateStatus.Created, o.Status));
        store.Verify(s => s.Set(It.IsAny<PlaybackCookieSeed>()), Times.Exactly(20));
    }
}
