using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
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

    private (Game Game, StreamResolutionOrchestrator Sut, FakeTimeProvider Time) Search(Task answer, out Task abandoned)
    {
        var abandonedRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        abandoned = abandonedRequest.Task;
        var game = _fixture.Build<Game>()
            .With(g => g.Start, new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc))
            .With(g => g.IsFinished, false)
            .Create();
        var page = _fixture.Build<StreamModel>()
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
            .Returns(new List<StreamSelectionCandidate>
            {
                _fixture.Build<StreamSelectionCandidate>().With(c => c.Stream, page).Create()
            });
        var time = new FakeTimeProvider(new DateTimeOffset(game.Start.AddDays(1)));
        var service = new LocalLanPlayService(
            new HttpClient(new Handler(async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
                    return Body("""{"capabilities":["play.stream","mp.chrome"],"version":"9.9.9"}""", "application/json");

                using var dropped = token.Register(() => abandonedRequest.TrySetResult());
                await answer.WaitAsync(token);
                return Body(
                    """{"type":"error","statusCode":404,"error":"MP page has no player.","reason":"no-player"}""" + "\n",
                    V2Ndjson.ContentType);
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

    private static HttpResponseMessage Body(string body, string contentType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) };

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

        public void OnNext(StreamResolutionProgress value)
        {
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
