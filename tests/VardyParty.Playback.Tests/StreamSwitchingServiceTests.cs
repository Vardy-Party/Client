using System;
using System.Collections.Generic;
using System.Linq;
using AutoFixture;
using VardyParty.Kernel;
using Xunit;
using VardyParty.Playback;
using VardyParty.TestSupport;

namespace VardyParty.Playback.Tests
{
    public class StreamSwitchingServiceTests
    {
        private readonly IFixture _fixture = AutoMoqFixture.Create();

        private EnrichedStream MakeStream(string url, string channel, int? bitrate = null, string? resolution = null)
        {
            var stream = _fixture.Build<Stream>()
                .With(s => s.Url, url)
                .With(s => s.Channel, channel)
                .With(s => s.PlayerStream, string.Empty)
                .With(s => s.BitrateKbps, bitrate ?? 0)
                .With(s => s.Resolution, resolution)
                .Create();

            StreamHealth? health = null;
            if (!string.IsNullOrWhiteSpace(resolution))
            {
                health = new StreamHealth();
                var trimmed = resolution.Trim();
                if (trimmed.EndsWith("p", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(trimmed.TrimEnd('p', 'P'), out var height) && height > 0)
                {
                    health.ProbedVideoHeight = height;
                }
                else
                {
                    var parts = trimmed.Split('x', 'X');
                    if (parts.Length == 2
                        && int.TryParse(parts[0], out var width) && width > 0
                        && int.TryParse(parts[1], out var pairHeight) && pairHeight > 0)
                    {
                        health.ProbedVideoWidth = width;
                        health.ProbedVideoHeight = pairHeight;
                    }
                }
            }

            var built = _fixture.Build<EnrichedStream>()
                .With(e => e.Stream, stream)
                .With(e => e.ResolvedM3U8Url, url)
                .With(e => e.Status, StreamResolutionStatus.Healthy);
            return health is null ? built.Without(e => e.Health).Create() : built.With(e => e.Health, health).Create();
        }

        private EnrichedStream MakeStream(string sourceUrl, string refererUrl, string channel)
        {
            var stream = _fixture.Build<Stream>()
                .With(s => s.Url, refererUrl)
                .With(s => s.Channel, channel)
                .With(s => s.PlayerStream, string.Empty)
                .With(s => s.BitrateKbps, 0)
                .Create();

            return _fixture.Build<EnrichedStream>()
                .With(e => e.Stream, stream)
                .With(e => e.Referer, refererUrl)
                .With(e => e.ResolvedM3U8Url, sourceUrl)
                .With(e => e.Status, StreamResolutionStatus.Healthy)
                .Without(e => e.Health)
                .Create();
        }

        [Fact]
        public void Initialize_PublishesNullOverlay()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            PlayerOverlayInfo? lastOverlay = _fixture.Build<PlayerOverlayInfo>()
                .With(i => i.Index, 1)
                .With(i => i.Total, 1)
                .Create();
            svc.OverlayInfoChanged.Subscribe(info => lastOverlay = info);

            // Act
            svc.Initialize("L", "H", "A");

            // Assert
            Assert.Null(lastOverlay);
        }

        [Fact]
        public void Cleanup_PublishesNullOverlay()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            PlayerOverlayInfo? lastOverlay = null;
            svc.OverlayInfoChanged.Subscribe(info => lastOverlay = info);
            svc.Initialize("L", "H", "A");
            var s1 = MakeStream("http://a", "ChannelA", 2500, "1080p");
            svc.AddHealthyStream(s1);
            var overlayAfterAdd = lastOverlay;

            // Act
            svc.Cleanup();

            // Assert
            Assert.NotNull(overlayAfterAdd);
            Assert.Null(lastOverlay);
        }

        [Fact]
        public void AddHealthyStream_PublishesOverlayInfo()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            PlayerOverlayInfo? lastOverlay = null;
            svc.OverlayInfoChanged.Subscribe(info => lastOverlay = info);
            svc.Initialize("L", "H", "A");
            var s = MakeStream("http://a", "ChannelA", 2500, "1080p");

            // Act
            svc.AddHealthyStream(s);

            // Assert
            Assert.NotNull(lastOverlay);
            Assert.Equal(1, lastOverlay!.Index);
            Assert.Equal(1, lastOverlay.Total);
            Assert.Equal("ChannelA", lastOverlay.Channel);
            Assert.Equal(2500, lastOverlay.BitrateKbps);
            Assert.Null(lastOverlay.Resolution);
            Assert.Equal("1080p", lastOverlay.ProbedResolution);
        }

        [Fact]
        public void SwitchToStream_UpdatesOverlayInfo()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            PlayerOverlayInfo? lastOverlay = null;
            svc.OverlayInfoChanged.Subscribe(info => lastOverlay = info);
            svc.Initialize("L", "H", "A");
            var s1 = MakeStream("http://a", "ChannelA", 2500, "1080p");
            var s2 = MakeStream("http://b", "ChannelB", 1500, "720p");
            svc.AddHealthyStream(s1);
            svc.AddHealthyStream(s2);

            // Act
            var switched = svc.SwitchToStream(1);

            // Assert
            Assert.True(switched);
            Assert.NotNull(lastOverlay);
            Assert.Equal(2, lastOverlay!.Index);
            Assert.Equal(2, lastOverlay.Total);
            Assert.Equal("ChannelB", lastOverlay.Channel);
            Assert.Equal(1500, lastOverlay.BitrateKbps);
            Assert.Null(lastOverlay.Resolution);
            Assert.Equal("720p", lastOverlay.ProbedResolution);
        }

        [Fact]
        public void AddHealthyStream_DeduplicatesByResolvedM3u8_WhenOnlyTokensDiffer()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            var first = MakeStream(
                "https://cdn.example.com/live/master.m3u8?token=abc123",
                "https://source.example.com/watch/match?auth=111",
                "ChannelA");
            var duplicateM3u8 = MakeStream(
                "https://CDN.example.com/live/master.m3u8?token=xyz789",
                "https://SOURCE.example.com/watch/match?auth=222",
                "ChannelB");

            // Act
            svc.AddHealthyStream(first);
            svc.AddHealthyStream(duplicateM3u8);

            // Assert
            Assert.Single(svc.GetHealthyStreams());
            Assert.Equal("ChannelA", svc.GetHealthyStreams()[0].Stream.Channel);
        }

        [Fact]
        public void AddHealthyStream_DeduplicatesByResolvedM3u8_WhenOnlyRefererDiffers()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            var first = MakeStream(
                "https://cdn.example.com/live/master.m3u8?token=abc123",
                "https://source.example.com/watch/match-one?auth=111",
                "ChannelA");
            var sameM3u8DifferentReferer = MakeStream(
                "https://cdn.example.com/live/master.m3u8?token=xyz789",
                "https://source.example.com/watch/match-two?auth=222",
                "ChannelB");

            // Act
            svc.AddHealthyStream(first);
            svc.AddHealthyStream(sameM3u8DifferentReferer);

            // Assert
            Assert.Single(svc.GetHealthyStreams());
            Assert.Equal("ChannelA", svc.GetHealthyStreams()[0].Stream.Channel);
        }

        [Fact]
        public void AddHealthyStream_DoesNotDeduplicate_WhenResolvedM3u8PathDiffers()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            var first = MakeStream(
                "https://cdn.example.com/live/one/master.m3u8?token=abc123",
                "https://source.example.com/watch/match?auth=111",
                "ChannelA");
            var differentM3u8 = MakeStream(
                "https://cdn.example.com/live/two/master.m3u8?token=xyz789",
                "https://source.example.com/watch/match?auth=222",
                "ChannelB");

            // Act
            svc.AddHealthyStream(first);
            svc.AddHealthyStream(differentM3u8);

            // Assert
            Assert.Equal(2, svc.GetHealthyStreams().Count);
        }

        [Fact]
        public void RemoveCurrentStream_LandsOnNextAtSameIndex_DoesNotSkip()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));
            svc.AddHealthyStream(MakeStream("http://b", "B"));
            svc.AddHealthyStream(MakeStream("http://c", "C"));
            var channelBeforeRemove = svc.GetCurrentStream()!.Stream.Channel;

            // Act
            var removed = svc.RemoveCurrentStream();

            // Assert
            Assert.Equal("A", channelBeforeRemove);
            Assert.True(removed);
            // Index stays at 0, which is now B — hosts must attach current, not SwitchToNext (that would skip to C).
            Assert.Equal("B", svc.GetCurrentStream()!.Stream.Channel);
            Assert.Equal(2, svc.GetHealthyStreams().Count);
            Assert.Equal(1, svc.GetCurrentStreamIndex());
        }

        [Fact]
        public void RemoveCurrentStream_LastNumber_WrapsToChannelOne()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));
            svc.AddHealthyStream(MakeStream("http://b", "B"));
            svc.AddHealthyStream(MakeStream("http://c", "C"));
            svc.SwitchToStream(2);

            // Act
            var removed = svc.RemoveCurrentStream();

            // Assert
            Assert.True(removed);
            Assert.Equal("A", svc.GetCurrentStream()!.Stream.Channel);
            Assert.Equal(1, svc.GetCurrentStreamIndex());
            Assert.Equal(2, svc.GetHealthyStreams().Count);
        }

        [Fact]
        public void RemoveRow_AheadOfTheCurrentRow_KeepsItCurrentUnderItsNewNumber()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            var first = MakeStream("http://a", "A");
            svc.AddHealthyStream(first);
            svc.AddHealthyStream(MakeStream("http://b", "B"));
            svc.SwitchToStream(1);
            var attachedOn = new List<int>();
            using var indexes = svc.CurrentStreamIndexChanged.Subscribe(attachedOn.Add);
            attachedOn.Clear();

            // Act
            var removed = svc.RemoveRow(first);

            // Assert
            Assert.True(removed);
            Assert.Equal("B", svc.GetCurrentStream()!.Stream.Channel);
            Assert.Equal(1, svc.GetCurrentStreamIndex());
            Assert.Empty(attachedOn);
        }

        [Fact]
        public void RemoveRow_NotInThePool_ChangesNothing()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));

            // Act
            var removed = svc.RemoveRow(MakeStream("http://b", "B"));

            // Assert
            Assert.False(removed);
            Assert.Single(svc.GetHealthyStreams());
        }

        [Fact]
        public void RemoveCurrentStream_SoleStream_EmptiesPool()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));

            // Act
            var removed = svc.RemoveCurrentStream();

            // Assert
            Assert.True(removed);
            Assert.Null(svc.GetCurrentStream());
            Assert.Empty(svc.GetHealthyStreams());
        }

        [Fact]
        public void SwitchToNext_WrapsAround()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));
            svc.AddHealthyStream(MakeStream("http://b", "B"));
            svc.SwitchToStream(1);

            // Act
            var switched = svc.SwitchToNextStream();

            // Assert
            Assert.True(switched);
            Assert.Equal("A", svc.GetCurrentStream()!.Stream.Channel);
        }

        [Fact]
        public void AddHealthyStream_MapsCodecsFromHealth()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            PlayerOverlayInfo? lastOverlay = null;
            svc.OverlayInfoChanged.Subscribe(info => lastOverlay = info);
            svc.Initialize("L", "H", "A");
            var stream = _fixture.Build<Stream>()
                .With(s => s.Url, "https://streams.example.com/a")
                .With(s => s.Channel, "Channel North")
                .With(s => s.BitrateKbps, 2500)
                .With(s => s.Resolution, "640x360")
                .Create();
            var health = _fixture.Build<StreamHealth>()
                .With(h => h.Resolution, "1280x720")
                .With(h => h.ProbedVideoWidth, 1280)
                .With(h => h.ProbedVideoHeight, 720)
                .With(h => h.VideoCodec, "avc1.4d401f")
                .With(h => h.AudioCodec, "mp4a.40.2")
                .With(h => h.Bitrate, 2500)
                .Create();
            var enriched = _fixture.Build<EnrichedStream>()
                .With(e => e.Stream, stream)
                .With(e => e.ResolvedM3U8Url, "https://cdn.example.com/a.m3u8")
                .With(e => e.Status, StreamResolutionStatus.Healthy)
                .With(e => e.Health, health)
                .Create();

            // Act
            svc.AddHealthyStream(enriched);

            // Assert
            Assert.NotNull(lastOverlay);
            Assert.Null(lastOverlay!.Resolution);
            Assert.Equal("1280x720", lastOverlay.ProbedResolution);
            Assert.Equal("H.264", lastOverlay.VideoCodec);
            Assert.Equal("AAC", lastOverlay.AudioCodec);
            Assert.Equal("16:9", lastOverlay.AspectRatio);
        }

        [Fact]
        public void GetNextHealthyStream_DoesNotChangeCurrent()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            svc.AddHealthyStream(MakeStream("http://a", "A"));
            svc.AddHealthyStream(MakeStream("http://b", "B"));

            // Act
            var next = svc.GetNextHealthyStream();

            // Assert
            Assert.Equal("B", next!.Stream.Channel);
            Assert.Equal("A", svc.GetCurrentStream()!.Stream.Channel);
        }

        [Fact]
        public void NoteSweepHealth_UnhealthyRow_StaysOnScreenButIsPassedOverUntilHealthyAgain()
        {
            // Arrange
            var svc = new StreamSwitchingService();
            svc.Initialize("L", "H", "A");
            var north = MakeStream("http://a", "North");
            var south = MakeStream("http://b", "South");
            svc.AddHealthyStream(north);
            svc.AddHealthyStream(south);

            // Act — a later sweep found North no longer healthy.
            svc.NoteSweepHealth(north, healthy: false);

            // Assert — the picture stays on North, and switching does not come back to it.
            Assert.Equal("North", svc.GetCurrentStream()!.Stream.Channel);
            Assert.True(svc.IsSkippedInCycle(north));
            Assert.Equal(1, svc.CountSwitchable());
            Assert.True(svc.SwitchToNextStream());
            Assert.Equal("South", svc.GetCurrentStream()!.Stream.Channel);
            Assert.False(svc.SwitchToNextStream());

            // A later sweep that finds North healthy puts it back in the switch order.
            svc.NoteSweepHealth(north, healthy: true);
            Assert.False(svc.IsSkippedInCycle(north));
            Assert.Equal(2, svc.CountSwitchable());
            Assert.True(svc.SwitchToNextStream());
            Assert.Equal("North", svc.GetCurrentStream()!.Stream.Channel);
        }
    }
}
