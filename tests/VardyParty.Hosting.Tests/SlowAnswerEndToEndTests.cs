using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using VardyParty.Kernel;
using VardyParty.LocalService.Abstractions;
using VardyParty.LocalService.V2;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#432: real LocalService client, resolver and orchestrator against a service that answers
/// only after the Client's own short wait has run out, and finds no stream list.
/// </summary>
public class SlowAnswerEndToEndTests
{
    private const string Endpoint = "http://10.0.0.4:5070";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ASlowNoStreamsAnswer_IsWaitedFor_AndSaidAsNoStreams_NeverAsUnavailable()
    {
        // Arrange: the game is past the live window, so the search ends with the pages' answers.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (game, sut, time) = Search(answer.Task, out _);
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        // The service says nothing for longer than the Client's seed wait.
        while (!overlay.Waiting && !run.IsCompleted && !cancel.IsCancellationRequested)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        var whileWaiting = overlay.View;

        // Act
        answer.SetResult();
        var outcome = await run;

        // Assert
        Assert.NotNull(whileWaiting);
        Assert.True(whileWaiting!.Spinning);
        Assert.Equal("Finding streams...", whileWaiting.Title);
        Assert.Equal("1 total • 0 tested • 0 healthy", whileWaiting.CountLabel);
        Assert.True(outcome.NoWorkingStreams);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.False(outcome.LocalServiceSlow);
        Assert.DoesNotContain(overlay.Statuses, s => s.Contains("unavailable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LeavingWhileTheAnswerIsAwaited_CancelsTheOpenRequest()
    {
        // Arrange
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (game, sut, time) = Search(answer.Task, out var abandoned);
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        while (!overlay.Waiting && !run.IsCompleted && !cancel.IsCancellationRequested)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        // Act
        await cancel.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => run);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        await abandoned.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ProgressLinesThenTheTimeLimit_SayQueuedThenResolving_AndSlow_NeverUnavailable()
    {
        // Arrange: the first request streams progress lines; any later one is refused at the limit at once.
        var body = new Pipe();
        var posts = 0;
        var askedForProgress = false;
        var (game, sut, _) = Search((request, _) =>
        {
            if (request.Method != HttpMethod.Post)
                return Task.FromResult(Body("{}", "application/json"));
            askedForProgress = request.Headers.Contains("X-Vardy-V2-Progress");
            return Task.FromResult(Interlocked.Increment(ref posts) == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(body.Reader.AsStream())
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue(V2Ndjson.ContentType) }
                    }
                }
                : Body(TimeLimitLine, V2Ndjson.ContentType, HttpStatusCode.GatewayTimeout));
        });
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await WriteAsync(body, """{"type":"progress","phase":"queued","elapsedSeconds":10}""");
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await UntilAsync(() => overlay.Saw("finish another search"));
        await WriteAsync(body, """{"type":"progress","phase":"resolving","elapsedSeconds":20}""");
        await UntilAsync(() => overlay.Saw("still looking at this page"));

        // Act
        await WriteAsync(body, TimeLimitLine);
        await body.Writer.CompleteAsync();
        var outcome = await run;

        // Assert
        Assert.True(askedForProgress);
        Assert.True(overlay.Saw("finish another search"));
        Assert.True(overlay.Saw("still looking at this page"));
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.False(outcome.NoWorkingStreams);
        Assert.False(overlay.Saw("unavailable"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASearchThatKeepsReporting_IsNotGivenUpOn_ButASilentOneIs(bool reports)
    {
        // Arrange: the first request stays open; any later one is refused at the limit at once.
        var body = new Pipe();
        var posts = 0;
        var (game, sut, time) = Search((request, _) =>
        {
            if (request.Method != HttpMethod.Post)
                return Task.FromResult(Body("{}", "application/json"));
            return Task.FromResult(Interlocked.Increment(ref posts) == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(body.Reader.AsStream())
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue(V2Ndjson.ContentType) }
                    }
                }
                : Body(TimeLimitLine, V2Ndjson.ContentType, HttpStatusCode.GatewayTimeout));
        });
        var phases = 0;
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await WriteAsync(body, """{"type":"progress","phase":"queued","elapsedSeconds":10}""");
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await UntilAsync(() => overlay.Saw("finish another search"));

        // Act: 100 seconds, with a progress line every ten from a service that reports. Each change of
        // phase is read off the status, so the line is known to have arrived before the clock moves on.
        for (var step = 0; step < 10 && !run.IsCompleted; step++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            if (!reports)
                continue;
            var queued = phases++ % 2 == 1;
            var seen = overlay.Count(queued ? "finish another search" : "still looking at this page");
            await WriteAsync(body, $$"""{"type":"progress","phase":"{{(queued ? "queued" : "resolving")}}","elapsedSeconds":20}""");
            await UntilAsync(() => overlay.Count(queued ? "finish another search" : "still looking at this page") > seen);
        }

        // A silent search runs out its waits and asks, and the search ends as slow.
        while (!reports && !run.IsCompleted && !cancel.IsCancellationRequested)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        var askedWhileOpen = Volatile.Read(ref posts);
        var endedWhileOpen = run.IsCompleted;
        await WriteAsync(body, """{"type":"error","statusCode":404,"error":"MP page has no player.","reason":"no-player"}""");
        await body.Writer.CompleteAsync();
        var outcome = await run;

        // Assert
        if (reports)
        {
            Assert.False(endedWhileOpen);
            Assert.Equal(1, askedWhileOpen);
            Assert.True(outcome.NoWorkingStreams);
            Assert.False(outcome.LocalServiceSlow);
            Assert.False(overlay.Saw("has not answered yet"));
        }
        else
        {
            Assert.True(endedWhileOpen);
            Assert.True(askedWhileOpen > 1);
            Assert.True(outcome.LocalServiceSlow);
            Assert.True(overlay.Saw("has not answered yet"));
        }
    }

    [Fact]
    public async Task ASearchThatReportsUntilTheServicesLimit_IsAskedOnce_AndSaidAsSlow()
    {
        // Arrange: every request would report, then hit the service's limit.
        var posts = 0;
        var (game, sut, _) = Search((request, _) =>
        {
            if (request.Method != HttpMethod.Post)
                return Task.FromResult(Body("{}", "application/json"));
            Interlocked.Increment(ref posts);
            return Task.FromResult(Body(
                """{"type":"progress","phase":"resolving","elapsedSeconds":290}""" + "\n" + TimeLimitLine + "\n",
                V2Ndjson.ContentType));
        });
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);

        // Assert
        Assert.Equal(1, posts);
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.Equal(1, outcome.DeferredStreamCount);
        Assert.True(overlay.Saw("has not answered yet"));
    }

    [Fact]
    public async Task TheTimeLimitSentAsTheHttpStatus_IsSaidAsSlow_NeverAsUnavailable()
    {
        // Arrange
        var (game, sut, _) = Search((_, _) =>
            Task.FromResult(Body(TimeLimitLine, V2Ndjson.ContentType, HttpStatusCode.GatewayTimeout)));
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        // Act
        var outcome = await sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);

        // Assert
        Assert.True(outcome.LocalServiceSlow);
        Assert.False(outcome.LocalServiceUnavailable);
        Assert.False(overlay.Saw("unavailable"));
    }

    [Fact]
    public async Task AnAnswerThatLandsAfterTheLastAsk_IsStillReadAsNoStreams()
    {
        // Arrange: the service answers once the last ask has given up, just before the Client
        // starts waiting for it (the sweep's first log line is written there).
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ILocalLanPlayService? client = null;
        _fixture.Inject<ILogger<StreamResolutionOrchestrator>>(new OnLog<StreamResolutionOrchestrator>("Local-service sweep started", () =>
        {
            var probe = (IV2HarvestProbe)client!;
            answer.TrySetResult();
            SpinWait.SpinUntil(
                () => probe.PendingV2Answer("https://pages.example.test/match") is null, TimeSpan.FromSeconds(30));
        }));
        var (game, sut, time) = Search(answer.Task, out _);
        client = _fixture.Create<ILocalLanPlayService>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);

        // Act: each ask runs out the Client's own wait.
        await RunClockUntilAnsweredAsync(time, answer.Task, run, cancel.Token);
        var outcome = await run;

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.False(outcome.LocalServiceSlow);
    }

    [Fact]
    public async Task AnAnswerThatLandsBetweenTheResolversVerdictAndTheSearchReadingIt_IsStillReadAsNoStreams()
    {
        // Arrange: the service answers as the resolver gives up on the last ask (its log line is
        // written there), before the search has seen that row.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ILocalLanPlayService? client = null;
        var verdicts = 0;
        _fixture.Inject<ILogger<StreamResolver>>(new OnLog<StreamResolver>("[StreamResolver] Deferring", () =>
        {
            if (Interlocked.Increment(ref verdicts) != 1 + StreamResolutionOrchestrator.DeferredRequeueDelays.Length)
                return;
            var probe = (IV2HarvestProbe)client!;
            answer.TrySetResult();
            SpinWait.SpinUntil(
                () => probe.PendingV2Answer("https://pages.example.test/match") is null, TimeSpan.FromSeconds(30));
        }));
        var (game, sut, time) = Search(answer.Task, out _);
        client = _fixture.Create<ILocalLanPlayService>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);

        // Act: each ask runs out the Client's own wait.
        await RunClockUntilAnsweredAsync(time, answer.Task, run, cancel.Token);
        var outcome = await run;

        // Assert
        Assert.True(outcome.NoWorkingStreams);
        Assert.False(outcome.LocalServiceSlow);
    }

    [Fact]
    public async Task APlayerThatLosesTheService_EndsTheSearch_AndCancelsTheOpenRequest()
    {
        // Arrange: one page's request is never answered; another row plays.
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() => opened = true)
            .Returns(viewer.Task);
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy).Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        var other = _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/other")
            .With(s => s.Channel, "Channel South")
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.PlayerStreams, [])
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var asksOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Inject<ILogger<StreamResolutionOrchestrator>>(
            new OnLog<StreamResolutionOrchestrator>("Local-service sweep stopped", () => asksOver.TrySetResult()));
        var (game, sut, time) = Search(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/play/", StringComparison.Ordinal))
                return Body("""{"url":"https://cdn.example.test/a.m3u8"}""", "application/json");
            token.Register(() => abandoned.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
            return Body("{}", "application/json");
        }, other);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        // Every ask runs out the Client's own wait; then the clock stops with the request still open.
        while (!asksOver.Task.IsCompleted && !run.IsCompleted && !cancel.IsCancellationRequested)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.LocalServiceUnavailable, true));
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.True(opened);
        Assert.True(outcome.LocalServiceUnavailable);
        await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task APlayedStreamAndAnotherBothWaitingForTheirCdn_ShareOneStatusLine()
    {
        // Arrange: one page plays; the service cannot reach the other's CDN.
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() => opened = true)
            .Returns(viewer.Task);
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy).Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        StreamModel Page(string url, string channel) => _fixture.Build<StreamModel>()
            .With(s => s.Url, url)
            .With(s => s.Channel, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.PlayerStreams, [])
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var (game, sut, _) = Search(
            (request, _) => Task.FromResult(request.RequestUri!.ToString().Contains("blocked", StringComparison.Ordinal)
                ? Body("""{"error":"Navigation timed out"}""", "application/json", HttpStatusCode.GatewayTimeout)
                : Body("""{"url":"https://cdn.example.test/a.m3u8"}""", "application/json")),
            Page("https://pages.example.test/blocked", "Channel South"),
            Page("https://pages.example.test/playing", "Channel North"));
        sut.UtcNow = () => game.Start.AddMinutes(1);
        var waits = 0;
        sut.CdnRecheckDelayAsync = (_, ct) =>
        {
            Interlocked.Increment(ref waits);
            return Task.Delay(Timeout.Infinite, ct);
        };
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await UntilAsync(() => opened && Volatile.Read(ref waits) == 1);

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await UntilAsync(() => Volatile.Read(ref waits) == 2);
        string last;
        lock (overlay.Statuses)
            last = overlay.Statuses[^1];
        await cancel.CancelAsync();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(2, waits);
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: 2 stream(s), next check in 30s", last);
    }

    [Fact]
    public async Task ALinePublishedWhileACdnRoundRuns_CountsEveryRowOnce()
    {
        // Arrange: one page plays and two cannot reach their CDN; on the recheck one of those
        // answers and the other's request stays open, so the round does not end.
        var viewer = new TaskCompletionSource<PlaybackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        _fixture.GetMock<INativeVideoPlayerService>()
            .Setup(p => p.PlayVideoAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() => opened = true)
            .Returns(viewer.Task);
        var healthy = _fixture.Build<StreamHealth>().With(h => h.Status, StreamHealthStatus.Healthy).Create();
        var checker = _fixture.GetMock<IStreamHealthChecker>();
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        checker.Setup(c => c.CheckStreamHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<StreamHealthProbe?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(healthy);
        StreamModel Page(string url, string channel) => _fixture.Build<StreamModel>()
            .With(s => s.Url, url)
            .With(s => s.Channel, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.PlayerStreams, [])
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        var deferrals = 0;
        _fixture.Inject<ILogger<StreamResolver>>(new OnLog<StreamResolver>(
            "[StreamResolver] Deferring", () => Interlocked.Increment(ref deferrals)));
        var rechecking = false;
        var (game, sut, _) = Search(
            async (request, token) =>
            {
                var asked = request.RequestUri!.ToString();
                if (Volatile.Read(ref rechecking) && asked.Contains("stuck", StringComparison.Ordinal))
                    await Task.Delay(Timeout.Infinite, token);
                return asked.Contains("playing", StringComparison.Ordinal)
                    ? Body("""{"url":"https://cdn.example.test/a.m3u8"}""", "application/json")
                    : Body("""{"error":"Navigation timed out"}""", "application/json", HttpStatusCode.GatewayTimeout);
            },
            Page("https://pages.example.test/blocked", "Channel South"),
            Page("https://pages.example.test/playing", "Channel North"),
            Page("https://pages.example.test/stuck", "Channel East"));
        sut.UtcNow = () => game.Start.AddMinutes(1);
        var cdnWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        sut.CdnRecheckDelayAsync = (_, ct) => Interlocked.Increment(ref waits) == 1
            ? cdnWait.Task.WaitAsync(ct)
            : Task.Delay(Timeout.Infinite, ct);
        var overlay = new Overlay();
        sut.ProgressUpdated.Subscribe(overlay);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = sut.StartAsync(game, _fixture.GetMock<INativeVideoPlayerService>().Object, cancel.Token);
        await UntilAsync(() => opened && Volatile.Read(ref waits) == 1);
        var before = Volatile.Read(ref deferrals);
        Volatile.Write(ref rechecking, true);
        cdnWait.SetResult();
        await UntilAsync(() => Volatile.Read(ref deferrals) > before);
        // The resolver's line comes just before the search takes the row.
        await Task.Delay(200);

        // Act
        viewer.SetResult(PlaybackResult.Completed(PlaybackCloseReasons.CdnUnreachable, true));
        await UntilAsync(() => Volatile.Read(ref waits) == 2);
        string last;
        lock (overlay.Statuses)
            last = overlay.Statuses[^1];
        await cancel.CancelAsync();
        await Record.ExceptionAsync(() => run);

        // Assert
        Assert.Equal(2, waits);
        Assert.Equal($"{CdnReachabilityPolicy.RecheckingMessage}: 3 stream(s), next check in 2 min", last);
    }

    private sealed class OnLog<T>(string line, Action reached) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains(line, StringComparison.Ordinal))
                reached();
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20);
    }

    /// <summary>
    /// Moves the Client's clock only while the service is silent. Once the answer is out, the Client needs
    /// real time to read it; a clock still running would expire the next wait or the harvest under a loaded
    /// machine and the answer would be said as slow.
    /// </summary>
    private static async Task RunClockUntilAnsweredAsync(
        FakeTimeProvider time, Task answered, Task run, CancellationToken cancellationToken)
    {
        while (!run.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            if (!answered.IsCompleted)
                time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
    }

    private const string TimeLimitLine =
        """{"type":"error","statusCode":504,"error":"v2 time limit reached before the page was finished","reason":"time-limit"}""";

    private static async Task WriteAsync(Pipe body, string line) =>
        await body.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));

    private (Game Game, StreamResolutionOrchestrator Sut, FakeTimeProvider Time) Search(Task answer, out Task abandoned)
    {
        var abandonedRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        abandoned = abandonedRequest.Task;
        return Search(async (_, token) =>
        {
            // Never disposed: the wait below can unwind first and would take the callback with it.
            token.Register(() => abandonedRequest.TrySetResult());
            await answer.WaitAsync(token);
            return Body(
                """{"type":"error","statusCode":404,"error":"MP page has no player.","reason":"no-player"}""" + "\n",
                V2Ndjson.ContentType);
        });
    }

    private (Game Game, StreamResolutionOrchestrator Sut, FakeTimeProvider Time) Search(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> post,
        StreamModel? another = null,
        StreamModel? first = null,
        StreamModel? third = null)
    {
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var page = first ?? _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages.example.test/match")
            .With(s => s.Channel, "Channel North")
            .With(s => s.Source, "mp")
            .With(s => s.ResolutionStrategy, "v2")
            .With(s => s.PlayerStream, string.Empty)
            .With(s => s.PlayerStreams, [])
            .With(s => s.StreamStatus, string.Empty)
            .Create();
        _fixture.GetMock<IStreamSelectionCoordinator>()
            .Setup(c => c.GetOrderedCandidates())
            .Returns(new[] { page, another, third }
                .OfType<StreamModel>()
                .Select(row => _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, row).Create())
                .ToList());
        var time = new FakeTimeProvider(new DateTimeOffset(game.Start.AddDays(1)));
        var service = new LocalLanPlayService(
            new HttpClient(new Handler(async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
                    return Body("""{"capabilities":["play.stream","mp.chrome"],"version":"9.9.9"}""", "application/json");

                return await post(request, token);
            })),
            Options.Create(new GamesApiSettings
            {
                CallTimeoutSeconds = 5,
                MaxRetries = 0,
                RefreshSchedule = 60,
                M3U8CallTimeoutSeconds = 5
            }),
            Array.Empty<IPlaybackTransportPlugin>(),
            NullLogger<LocalLanPlayService>.Instance);
        service.DiscoverOverrideForTests = _ => Task.FromResult<string?>(null);
        service.DelayAsync = (_, _) => Task.CompletedTask;
        service.EndpointsForTests.Remember(Endpoint, DateTimeOffset.UtcNow);
        service.Time = time;
        _fixture.Inject<ILocalLanPlayService>(service);
        _fixture.Inject<IStreamSwitchingService>(new StreamSwitchingService());
        _fixture.Inject<IDiscoveredChipNormalizer>(new V2PlaybackTransportPlugin());
        var resolver = _fixture.Create<StreamResolver>();
        resolver.DelayAsync = (_, _) => Task.CompletedTask;
        _fixture.Inject<IStreamResolver>(resolver);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        sut.UtcNow = () => game.Start.AddDays(1);
        sut.DelayAsync = (_, _) => Task.CompletedTask;
        sut.LiveRefreshDelayAsync = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        return (game, sut, time);
    }

    private static HttpResponseMessage Body(string body, string contentType, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }

    private sealed class Overlay : IObserver<StreamResolutionProgress>
    {
        private volatile StreamResolveOverlayView? _view;

        public List<string> Statuses { get; } = [];

        /// <summary>The overlay as it stood when the Client began waiting on the open request.</summary>
        public StreamResolveOverlayView? View => _view;

        public bool Waiting => _view is not null;

        public int Count(string text)
        {
            lock (Statuses)
                return Statuses.FindAll(s => s.Contains(text, StringComparison.OrdinalIgnoreCase)).Count;
        }

        public bool Saw(string text)
        {
            lock (Statuses)
                return Statuses.Exists(s => s.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        public void OnNext(StreamResolutionProgress value)
        {
            lock (Statuses)
                Statuses.Add(value.Status);
            if (value.StillChecking)
                _view = StreamResolveOverlayProgress.View(value);
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
