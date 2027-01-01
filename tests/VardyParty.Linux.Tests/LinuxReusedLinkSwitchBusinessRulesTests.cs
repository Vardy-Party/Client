using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Kernel;
using VardyParty.Linux.Services;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Linux.Tests;

/// <summary>
/// No repeated footage on Linux: a channel whose kept link is the feed on screen is passed over for
/// the next one, and with none left the picture stays as it is (Client#521;
/// docs/STREAM_PLAYBACK_RULES.md "No loops" rule 3).
/// </summary>
public class LinuxReusedLinkSwitchBusinessRulesTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly StreamSwitchingService _pool = new();

    private EnrichedStream Row(string channel) => _fixture.Build<EnrichedStream>()
        .With(e => e.Stream, _fixture.Build<StreamModel>()
            .With(s => s.Url, "https://pages-one.example.test/match")
            .With(s => s.Channel, $"English - Channel {channel}")
            .With(s => s.PlayerStream, channel)
            .With(s => s.Source, "fb")
            .With(s => s.ResolutionStrategy, "v1")
            .With(s => s.Reputation, StreamReputation.None)
            .With(s => s.StreamStatus, string.Empty)
            .Create())
        .With(e => e.ResolvedM3U8Url, $"https://cdn.example.test/{channel}/index.m3u8")
        .With(e => e.UnusedResolvedUrl, true)
        .Without(e => e.RewrittenSegments)
        .With(e => e.Status, StreamResolutionStatus.Healthy)
        .Without(e => e.Health)
        .Create();

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AKeptLinkOntoTheFeedOnScreen_IsPassedOver(int channels)
    {
        // Arrange: the first channel's picture is up; the second's kept link has become the same feed.
        var rows = new[] { "north", "south", "east" }.Take(channels).Select(Row).ToList();
        rows.ForEach(_pool.AddHealthyStream);
        var session = new PlaybackSessionController();
        var attaches = new List<EnrichedStream>();
        LinuxIndexSwitch? linux = null;
        var suppressed = false;
        var actions = new PlaybackPoolCommandActions(
            session,
            _pool,
            resolveFresh: null,
            (url, cached, force) =>
            {
                attaches.Add(_pool.GetCurrentStream()!);
                session.BeginAttach(url, cached, force);
            },
            command =>
            {
                if (command.SwitchPoolToNext)
                    _pool.SwitchToNextStream();
            });
        linux = new LinuxIndexSwitch(
            actions,
            _pool,
            session,
            _ => { },
            action =>
            {
                suppressed = true;
                try { action(); }
                finally { suppressed = false; }
            },
            NullLogger.Instance);
        session.BeginAttach(rows[0].ResolvedM3U8Url!, usedCachedUrl: false);
        session.Handle(MediaEngineEvent.Ready(session.Snapshot.AttachGeneration));
        _pool.ConfirmPlaying(rows[0]);
        rows[1].ResolvedM3U8Url = rows[0].ResolvedM3U8Url + "?token=2";
        using var host = _pool.CurrentStreamIndexChanged.Subscribe(new Indexes(() =>
        {
            if (!suppressed && !ReferenceEquals(_pool.GetCurrentStream(), rows[0]))
                _ = linux!.SwitchAsync();
        }));

        // Act
        _pool.SwitchToStream(1);
        await Task.Yield();

        // Assert
        Assert.Equal(rows.Skip(2), attaches);
        Assert.Same(rows.ElementAtOrDefault(2) ?? rows[0], _pool.GetCurrentStream());
    }

    private sealed class Indexes(System.Action changed) : System.IObserver<int>
    {
        public void OnNext(int value) => changed();

        public void OnError(System.Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }
}
