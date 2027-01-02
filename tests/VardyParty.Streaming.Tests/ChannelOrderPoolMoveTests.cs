using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming.Tests;

/// <summary>
/// Client#505: a late answer can number a channel ahead of others at any time, so the orchestrator
/// moves the pool by row and never by a number it read earlier.
/// </summary>
public class ChannelOrderPoolMoveTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LocalServiceConnection _connection = new();
    private readonly StreamSwitchingService _pool;
    private readonly Game _game;

    public ChannelOrderPoolMoveTests()
    {
        _pool = new StreamSwitchingService(connection: _connection);
        _game = _fixture.Create<Game>();
    }

    // ---- unit ----

    [Fact]
    public void RemoveFromPool_RemovesTheRowWithoutSelectingIt()
    {
        // Arrange
        var failed = Row("two");
        var switching = _fixture.GetMock<IStreamSwitchingService>();
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        sut.RemoveFromPool(failed);

        // Assert
        switching.Verify(s => s.RemoveRow(failed), Times.Once);
        switching.Verify(s => s.SwitchToRow(It.IsAny<EnrichedStream>()), Times.Never);
        switching.Verify(s => s.SwitchToStream(It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public void RemoveFromPool_OfAChannelThatIsNotCurrent_DoesNotMoveTheViewer()
    {
        // Arrange
        var (one, two) = (Add("one"), Add("two"));
        Add("three");
        _fixture.Inject<IStreamSwitchingService>(_pool);
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var attachedOn = new List<int>();
        using var indexes = _pool.CurrentStreamIndexChanged.Subscribe(attachedOn.Add);
        attachedOn.Clear();

        // Act
        sut.RemoveFromPool(two);

        // Assert
        Assert.Equal(["one", "three"], Channels());
        Assert.Same(one, _pool.GetCurrentStream());
        Assert.Empty(attachedOn);
    }

    // ---- business rules ----

    [Fact]
    public void ALateAnswerDuringARemoval_DoesNotCostAHealthyChannel()
    {
        // Arrange — "late" is numbered ahead just as the pool is read.
        Listed("late", "one", "two");
        var one = Add("one");
        var two = Add("two");
        var arrive = Arrives("late");
        var sut = OverThePool(arrive);
        arrive.Armed = true;

        // Act
        sut.RemoveFromPool(two);

        // Assert
        Assert.Equal(["late", "one"], Channels());
        Assert.Same(one, _pool.GetCurrentStream());
    }

    // ---- end to end ----

    [Fact]
    public async Task AFailedStart_RemovesOnlyItsOwnChannel_WhenALateAnswerArrivesDuringIt()
    {
        // Arrange — the row to start has no link and gets none.
        Listed("late", "one", "two");
        var one = Add("one");
        var two = Add("two");
        two.ResolvedM3U8Url = null;
        var arrive = Arrives("late");
        var api = _fixture.GetMock<IApiService>();
        api.Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => arrive.Armed = true)
            .ReturnsAsync((M3U8Response?)null);
        var sut = OverThePool(arrive);

        // Act
        await sut.RunPlaybackChainAsync(_game, two, Closes(), () => { }, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(["late", "one"], Channels());
    }

    [Fact]
    public async Task ADeadPlayerSessionOnTheLastNumber_PlaysChannelOneNext()
    {
        // Arrange — the viewer's row is the last one, and its session ends without playing.
        var one = Add("one");
        Add("two");
        var three = Add("three");
        _pool.SwitchToStream(2);
        _fixture.GetMock<IApiService>().Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        _fixture.Inject<IStreamSwitchingService>(_pool);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        var opened = new List<string>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Add(url);
                return new PlaybackResult
                {
                    Message = url == three.ResolvedM3U8Url ? "Playback failed" : PlaybackCloseReasons.UserClosed,
                };
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        await sut.RunPlaybackChainAsync(_game, three, player.Object, () => { }, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(one.ResolvedM3U8Url, opened[^1]);
        Assert.Same(one, _pool.GetCurrentStream());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeadPlayerSessionOnTheLastNumber_NeverReopensATriedChannel(bool anotherUntried)
    {
        // Arrange: channel one was tried, and the viewer's row is the last one.
        var one = Add("one");
        var two = Add("two");
        var three = Add("three");
        _pool.SwitchToStream(2);
        _pool.MarkTriedInCycle(one, null, "Couldn't switch");
        if (!anotherUntried)
            _pool.MarkTriedInCycle(two, null, "Couldn't switch");
        _fixture.GetMock<IApiService>().Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        _fixture.Inject<IStreamSwitchingService>(_pool);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        var opened = new List<string>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync((string url, string _, string _, Func<Task>? _, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                opened.Add(url);
                return new PlaybackResult
                {
                    Message = url == three.ResolvedM3U8Url ? "Playback failed" : PlaybackCloseReasons.UserClosed,
                };
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();
        var parked = false;

        // Act
        await sut.RunPlaybackChainAsync(_game, three, player.Object, () => parked = true, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.DoesNotContain(one.ResolvedM3U8Url!, opened);
        Assert.Equal(anotherUntried, opened.Contains(two.ResolvedM3U8Url!));
        Assert.Equal(!anotherUntried, parked);
    }

    [Theory]
    [InlineData(PlaybackPolicy.NoWorkingStreamReason, true)]
    [InlineData("Playback failed", false)]
    public async Task ASessionThatEnds_CostsAnotherChannelOnlyWhenItDidNotDealWithTheFailureItself(string message, bool kept)
    {
        // Arrange: channel one was left as unreachable; the session opens channel two, which fails and is
        // removed, then ends (Client#543).
        var one = Add("one");
        var two = Add("two");
        _pool.SwitchToStream(1);
        _pool.MarkTriedInCycle(one, null, PlaybackCloseReasons.CdnUnreachable);
        _fixture.Inject<IStreamSwitchingService>(_pool);
        _fixture.GetMock<IApiService>().Setup(a => a.GetM3U8UrlAsync(It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((M3U8Response?)null);
        var reported = new List<StreamHealthReport>();
        _fixture.GetMock<IStreamHealthService>()
            .Setup(s => s.ReportHealthAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<StreamHealthReport>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, StreamHealthReport, CancellationToken>((_, _, _, r, _) => reported.Add(r))
            .Returns(Task.CompletedTask);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(() =>
            {
                _pool.MarkTriedInCycle(two, null, "Couldn't switch");
                _pool.RemoveCurrentStream();
                return Task.FromResult(PlaybackResult.Completed(message, true));
            });
        var sut = _fixture.Create<StreamResolutionOrchestrator>();

        // Act
        await sut.RunPlaybackChainAsync(_game, two, player.Object, () => { }, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(kept ? ["one"] : [], Channels());
        Assert.Equal(kept ? 0 : 1, reported.Count(r => r.Status == "failed" && r.StreamUrl == one.Stream.Url));
    }
    [Fact]
    public async Task NextOpensThePreparedRow_WhenAChannelIsNumberedAheadOfItAsItIsPicked()
    {
        // Arrange
        Listed("one", "two", "three");
        var one = Add("one");
        var three = Add("three");
        var arrive = Arrives("two");
        // The answer must land on Next's own pick. A warm-up that gets an address reads the upcoming
        // row again off the test's thread, and could take the answer first (Client#511).
        _fixture.GetMock<IApiService>()
            .Setup(a => a.ResolveM3U8ForPlaybackAsync(It.IsAny<StreamModel>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var sut = OverThePool(arrive);
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(async (string _, string _, string _, Func<Task>? next, string? _, string? _, string? _,
                IReadOnlyDictionary<string, string>? _) =>
            {
                arrive.Armed = true;
                await next!();
                return new PlaybackResult { Success = true, Message = PlaybackCloseReasons.UserClosed };
            });

        // Act
        await sut.RunPlaybackChainAsync(_game, one, player.Object, () => { }, new object(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal(["one", "two", "three"], Channels());
        Assert.Same(three, _pool.GetCurrentStream());
    }

    private sealed class Arrival(Action add)
    {
        public bool Armed { get; set; }

        public void Now()
        {
            if (!Armed)
                return;
            Armed = false;
            add();
        }
    }

    private Arrival Arrives(string channel) => new(() => Add(channel));

    /// <summary>The pool, with an answer landing as it is next read or moved.</summary>
    private StreamResolutionOrchestrator OverThePool(Arrival arrival)
    {
        var switching = _fixture.GetMock<IStreamSwitchingService>();
        switching.Setup(s => s.GetCurrentStream()).Returns(() => _pool.GetCurrentStream());
        switching.Setup(s => s.CurrentExit).Returns(() => _pool.CurrentExit);
        switching.Setup(s => s.CurrentWantsVpn).Returns(() => _pool.CurrentWantsVpn);
        switching.Setup(s => s.IsSkippedInCycle(It.IsAny<EnrichedStream?>()))
            .Returns((EnrichedStream? row) => _pool.IsSkippedInCycle(row));
        switching.Setup(s => s.WouldWrapOnNext()).Returns(() => _pool.WouldWrapOnNext());
        switching.Setup(s => s.GetHealthyStreams()).Returns(() =>
        {
            var read = _pool.GetHealthyStreams().ToArray();
            arrival.Now();
            return read;
        });
        switching.Setup(s => s.SwitchToStream(It.IsAny<int>())).Returns((int index) => _pool.SwitchToStream(index));
        switching.Setup(s => s.SwitchToRow(It.IsAny<EnrichedStream>())).Returns((EnrichedStream row) =>
        {
            arrival.Now();
            return ((IStreamSwitchingService)_pool).SwitchToRow(row);
        });
        switching.Setup(s => s.RemoveRow(It.IsAny<EnrichedStream>())).Returns((EnrichedStream row) =>
        {
            arrival.Now();
            return _pool.RemoveRow(row);
        });
        switching.Setup(s => s.GetNextHealthyStream()).Returns(() =>
        {
            var next = _pool.GetNextHealthyStream();
            arrival.Now();
            return next;
        });
        switching.Setup(s => s.SwitchToNextStream()).Returns(() => _pool.SwitchToNextStream());
        return _fixture.Create<StreamResolutionOrchestrator>();
    }

    private IPlaybackLauncher Closes()
    {
        var player = _fixture.GetMock<IPlaybackLauncher>();
        player.Setup(p => p.PlayVideoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .ReturnsAsync(new PlaybackResult { Message = PlaybackCloseReasons.UserClosed });
        return player.Object;
    }

    /// <summary>An earlier search listed these; the exit then changed and a new search began.</summary>
    private void Listed(params string[] channels)
    {
        _pool.Initialize(_game.ApiLeague, _game.Home, _game.Away);
        foreach (var channel in channels)
            Add(channel);
        _connection.NoteExitChanged();
        _pool.Initialize(_game.ApiLeague, _game.Home, _game.Away);
    }

    private EnrichedStream Add(string channel)
    {
        var row = Row(channel);
        _pool.AddHealthyStream(row);
        return row;
    }

    private EnrichedStream Row(string channel) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{channel}")
            .With(s => s.Channel, channel)
            .With(s => s.Reputation, StreamReputation.None)
            .Without(s => s.PlayerStream)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/index.m3u8")
        .With(e => e.ResolvedUnderExit, () => _connection.ExitGeneration)
        .Without(e => e.ResolvedUnderVpn)
        .Without(e => e.Health)
        .Create();

    private IEnumerable<string?> Channels() => _pool.GetHealthyStreams().Select(r => r.Stream.Channel);
}
