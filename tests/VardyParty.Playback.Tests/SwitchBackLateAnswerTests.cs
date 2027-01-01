using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Playback.Tests;

/// <summary>
/// Client#524: what a switch-back asks for and is answered after the exit or the watch has changed.
/// </summary>
public class SwitchBackLateAnswerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly LocalServiceConnection _connection = new();

    // ---- unit ----

    [Theory]
    [InlineData(false, 403)] // the row's own link
    [InlineData(false, 200)]
    [InlineData(true, 403)] // a link just asked for
    public async Task AnAnswerToAProbeDuringWhichTheExitChanged_IsNoAnswer(bool changedBefore, int status)
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var candidate = SwitchBackCommands.FromRow(row)!;
        if (changedBefore)
            _connection.NoteExitChanged();
        var inner = Inner(_ =>
        {
            _connection.NoteExitChanged();
            return new SwitchBackProbeResult(status == 200, status);
        });
        var sut = new ExitAwareSwitchBackProbe(inner, pool, Resolves(Fresh(1)));

        // Act
        var result = await sut.ProbeAsync(candidate, CancellationToken.None);

        // Assert
        Assert.Equal(SwitchBackProbeResult.Unreachable, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheArmToken_IsCancelledWithItsArm(bool replaced)
    {
        // Arrange
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        var candidate = SwitchBackCommands.FromRow(Row(1))!;
        var arm = session.Arm(candidate, now);
        var token = session.ArmToken(arm);
        var before = token.IsCancellationRequested;

        // Act
        if (replaced)
            session.Arm(candidate, now);
        else
            session.Cancel(_fixture.Create<string>());
        var signalled = token.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));

        // Assert
        Assert.False(before);
        Assert.True(signalled);
    }

    // ---- business rules ----

    [Fact]
    public async Task Rule_ARefusalOfALinkFromAnEarlierExit_DoesNotCancelTheReturn()
    {
        // Arrange
        var row = Row(1);
        var pool = Pool(row);
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        var arm = session.Arm(SwitchBackCommands.FromRow(row)!, now);
        var sut = new ExitAwareSwitchBackProbe(
            Inner(_ =>
            {
                _connection.NoteExitChanged();
                return new SwitchBackProbeResult(false, 403);
            }),
            pool,
            Resolves(Fresh(1)));

        // Act
        var result = await sut.ProbeAsync(session.Candidate!, CancellationToken.None);
        session.NoteProbe(arm, result, now);

        // Assert
        Assert.True(session.IsArmed);
    }

    [Fact]
    public async Task Rule_ReplacingTheWatch_EndsTheOldRequest_AndTheSameLoopServesTheNewOne()
    {
        // Arrange: the first watch's request is never answered.
        var session = new SwitchBackSession();
        var now = _fixture.Create<DateTimeOffset>();
        var first = SwitchBackCommands.FromRow(Row(1))!;
        var second = SwitchBackCommands.FromRow(Row(2))!;
        session.Arm(first, now);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var served = new List<string>();
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var loop = SwitchBackLoop.RunAsync(
            session,
            async (candidate, token) =>
            {
                if (candidate == first)
                {
                    asked.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                served.Add(candidate.PlaylistUrl);
                done.Cancel();
                return SwitchBackProbeResult.Unreachable;
            },
            (_, _, _) => Task.CompletedTask,
            delay: (wait, _) =>
            {
                now += wait;
                return Task.CompletedTask;
            },
            clock: () => now,
            cancellationToken: done.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // Act
        session.Arm(second, now);
        await loop.WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.Equal([second.PlaylistUrl], served);
    }

    private EnrichedStream Row(int channel) => _fixture.Build<EnrichedStream>()
        .OmitAutoProperties()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, $"https://streams.example.test/{channel}")
            .With(s => s.Channel, $"channel {channel}")
            .Create())
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/old.m3u8")
        .With(e => e.ResolvedUnderExit, _connection.ExitGeneration)
        .Create();

    private static string Fresh(int channel) => $"https://cdn.example.test/{channel}/new.m3u8";

    private StreamSwitchingService Pool(params EnrichedStream[] rows)
    {
        var pool = new StreamSwitchingService(logger: null, _connection);
        pool.Initialize("Fictional League", "Home United", "Away City");
        foreach (var row in rows)
            pool.AddHealthyStream(row);
        return pool;
    }

    private ISwitchBackProbe Inner(Func<SwitchBackCandidate, SwitchBackProbeResult> answer)
    {
        var probe = _fixture.GetMock<ISwitchBackProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<SwitchBackCandidate>(), It.IsAny<CancellationToken>()))
            .Returns((SwitchBackCandidate c, CancellationToken _) => Task.FromResult(answer(c)));
        return probe.Object;
    }

    private ResolveFreshPlaybackUrlAsync Resolves(string url) => (row, _) =>
    {
        row.ResolvedM3U8Url = url;
        row.ResolvedUnderExit = _connection.ExitGeneration;
        return Task.FromResult<string?>(url);
    };
}
