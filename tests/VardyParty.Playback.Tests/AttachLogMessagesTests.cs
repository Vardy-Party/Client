using System;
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
/// The attach / source-creation / switch-lock log lines name a host and short hashes, never a URL,
/// a query string, a token path segment, a cookie name or a cookie value.
/// </summary>
public class AttachLogMessagesTests
{
    private const string TokenSegment = "token-AbCdEf0123456789AbCdEf0123456789XyZ";
    private const string QuerySecret = "SECRETSIGNATURE99";
    private const string CookieName = "hlsSessionName";
    private const string CookieValue = "cookie-value-8c1d2e3f";
    private static readonly Uri Source = new($"https://edge7.fictional-lane.test:8443/{TokenSegment}/live/oak/index.m3u8?sig={QuerySecret}&e=1796000000");
    private static readonly AttachLogContext Context = new(12, "Oak Lane US", "Oak Lane US", 3);
    private static readonly string[] Secrets = [TokenSegment, QuerySecret, CookieName, CookieValue, "sig=", "?", "://", "/live/oak", "index.m3u8"];

    private static IEnumerable<string> AllMessages() =>
    [
        AttachLogMessages.Attach(Context, Source),
        AttachLogMessages.Attach(Context, Source, failed: true),
        AttachLogMessages.CreateStart(Context, Source),
        AttachLogMessages.CreateEnd(Context, Source, "ok", 41),
        AttachLogMessages.CreateEnd(Context, Source, "timeout", 15000),
        AttachLogMessages.CreateTimedOut(Context, Source, 15000),
        AttachLogMessages.CreateStatus(Context, Source, "ManifestParseFailure"),
        AttachLogMessages.CreateAbandoned(Context, Source, 220),
        AttachLogMessages.Seeded(Source, 2, 0, 2, 0),
        AttachLogMessages.QueuedBehind(Context, 11, "feedhub-oak", 4100),
        AttachLogMessages.QueuedLong(Context, 11, "feedhub-oak", 4100),
        AttachLogMessages.LockReleased(Context, 15003),
        AttachLogMessages.Route(Context, AdaptiveSourceRoutePolicy.Choose(true)),
        AttachLogMessages.Route(Context, AdaptiveSourceRoutePolicy.Choose(false)),
        AttachLogMessages.ManagedFetch(Context, Source, 200, 41),
        AttachLogMessages.ManagedFetchFailed(Context, Source, "HttpRequestException", 41),
        AttachLogMessages.ManagedRouteSummary(Context, 2, 0)
    ];

    [Fact]
    public void EveryMessage_NamesTheHostButNeverAUrlQueryTokenOrCookie()
    {
        // Arrange

        // Act
        var messages = AllMessages().ToList();

        // Assert
        Assert.All(messages, message =>
        {
            foreach (var secret in Secrets)
                Assert.DoesNotContain(secret, message, StringComparison.Ordinal);
        });
        Assert.Contains(messages, m => m.Contains("edge7.fictional-lane.test", StringComparison.Ordinal));
    }

    [Fact]
    public void CreateStatus_NamesTheStatusAndTheSourceButNotTheUrl()
    {
        // Arrange

        // Act
        var line = AttachLogMessages.CreateStatus(Context, Source, "ManifestParseFailure");

        // Assert
        Assert.Matches(
            @"^AdaptiveSource create returned ManifestParseFailure: switch=#12 channel=3 row=Oak Lane US chip=Oak Lane US source=edge7\.fictional-lane\.test/[0-9a-f]{8}$",
            line);
    }

    [Theory]
    [InlineData("https://edge7.fictional-lane.test:8443/token-AbCdEf0123456789AbCdEf0123456789XyZ/live/oak/index.m3u8?sig=SECRETSIGNATURE99")]
    [InlineData("not a url token-AbCdEf0123456789AbCdEf0123456789XyZ?sig=SECRETSIGNATURE99")]
    [InlineData(null)]
    public void SourceOrUnknown_NeverEchoesTheUrlBack(string? url)
    {
        // Arrange

        // Act
        var text = AttachLogMessages.SourceOrUnknown(url);

        // Assert
        foreach (var secret in Secrets)
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Matches(@"^(edge7\.fictional-lane\.test/[0-9a-f]{8}|\(unparseable\))$", text);
    }

    [Fact]
    public void Attach_ShowsChannelRowChipSourceAndFeed_InTheAgreedShape()
    {
        // Arrange

        // Act
        var line = AttachLogMessages.Attach(Context, Source);

        // Assert
        Assert.Matches(
            @"^Playback attach: channel=3 row=Oak Lane US chip=Oak Lane US source=edge7\.fictional-lane\.test/[0-9a-f]{8} feed=[0-9a-f]{8} switch=#12$",
            line);
    }

    [Fact]
    public void Feed_IsTheSameForTheSameChannelWithNewTokens_AndDiffersPerChannel()
    {
        // Arrange
        var sameChannelNewToken = new Uri("https://edge7.fictional-lane.test:8443/token-ZyXwVu9876543210ZyXwVu9876543210AbC/live/oak/index.m3u8?sig=other");
        var otherChannel = new Uri($"https://edge7.fictional-lane.test:8443/{TokenSegment}/live/elm/index.m3u8?sig={QuerySecret}");

        // Act
        var feed = AttachLogMessages.Feed(Source);

        // Assert
        Assert.Equal(feed, AttachLogMessages.Feed(sameChannelNewToken));
        Assert.NotEqual(feed, AttachLogMessages.Feed(otherChannel));
        Assert.NotEqual(AttachLogMessages.Source(Source), AttachLogMessages.Source(sameChannelNewToken));
    }

    [Fact]
    public void CreateTimedOut_ReadsLikeTheAgreedWarning()
    {
        // Arrange

        // Act
        var line = AttachLogMessages.CreateTimedOut(Context, Source, 15000);

        // Assert
        Assert.Equal("AdaptiveSource create timed out after 15000ms (host=edge7.fictional-lane.test, row=Oak Lane US, switch=#12)", line);
    }

    [Fact]
    public void Row_ThatLooksLikeAUrl_IsRedacted_AndALongOneIsShortened()
    {
        // Arrange
        var urlRow = new AttachLogContext(1, $"https://leak.fictional-lane.test/{TokenSegment}", string.Empty, 1);
        var longRow = new AttachLogContext(2, new string('a', 300), string.Empty, 2);

        // Act
        var redacted = AttachLogMessages.Attach(urlRow, Source);
        var shortened = AttachLogMessages.Attach(longRow, Source);

        // Assert
        Assert.DoesNotContain("leak.fictional-lane.test", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(TokenSegment, redacted, StringComparison.Ordinal);
        Assert.Contains("row=(redacted)", redacted, StringComparison.Ordinal);
        Assert.True(shortened.Length < 260);
    }

    [Fact]
    public void Hash8_IsStableEightHexCharacters_AndNeverEmpty()
    {
        // Arrange

        // Act
        var first = AttachLogMessages.Hash8("/a?b=1");
        var again = AttachLogMessages.Hash8("/a?b=1");

        // Assert
        Assert.Equal(first, again);
        Assert.Matches("^[0-9a-f]{8}$", first);
        Assert.Matches("^[0-9a-f]{8}$", AttachLogMessages.Hash8(null));
    }

    [Fact]
    public void PoolSnapshot_ListsChannelRowHostAndHash_WithoutAnyUrlPartOrToken()
    {
        // Arrange
        var other = new Uri("https://edge9.fictional-lane.test/token-ZzZzZzZz0123456789ZzZzZzZz0123456789/live/elm/index.m3u8?sig=other");
        var entries = new[]
        {
            AttachLogMessages.PoolEntry(1, "Elm Lane EN", Source),
            AttachLogMessages.PoolEntry(2, "Oak Lane US", other),
            AttachLogMessages.PoolEntry(3, "No Url", null)
        };

        // Act
        var line = AttachLogMessages.PoolSnapshot(12, 2, entries);

        // Assert
        Assert.StartsWith("Pool at switch #12 (playing channel=2): 1:Elm Lane EN@edge7.fictional-lane.test/", line, StringComparison.Ordinal);
        Assert.Contains("| 3:No Url@? ", line + " ", StringComparison.Ordinal);
        foreach (var secret in new[] { TokenSegment, QuerySecret, "token-ZzZz", "sig=", "://", "index.m3u8" })
            Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "HttpRequestException(403)")]
    [InlineData(HttpStatusCode.Unauthorized, "HttpRequestException(401)")]
    [InlineData(HttpStatusCode.BadGateway, "HttpRequestException(502)")]
    public async Task Pipeline_OnAnHttpStatusFailure_NamesTheStatusButNotTheMessage(HttpStatusCode status, string expected)
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));
        var failure = new HttpRequestException($"Response status code does not indicate success for {Source}", null, status);

        // Act
        await pipeline.CreateAsync(Source, null, _ => Task.FromException<byte[]>(failure), (_, _) => Task.FromResult("x"), CancellationToken.None);

        // Assert
        Assert.Contains(lines, l => l.Message.Contains($"outcome={expected} ", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain(QuerySecret, l.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pipeline_OnAnHttpFailureWithoutAStatus_NamesOnlyTheType()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));

        // Act
        await pipeline.CreateAsync(Source, null, _ => Task.FromException<byte[]>(new HttpRequestException("connect failed")), (_, _) => Task.FromResult("x"), CancellationToken.None);

        // Assert
        Assert.Contains(lines, l => l.Message.Contains("outcome=HttpRequestException elapsed=", StringComparison.Ordinal));
    }

    // ---------- the pipeline's own lines, captured ----------

    private static (LogLines Lines, PlaylistAttachPipeline<string> Pipeline) Pipeline(
        TimeSpan budget,
        Func<Uri, IEnumerable<Cookie>?>? jar = null)
    {
        var lines = new LogLines();
        var store = new NullStore();
        var pipeline = new PlaylistAttachPipeline<string>(
            store,
            jar ?? (_ => [new Cookie(CookieName, CookieValue, "/", "edge7.fictional-lane.test")]),
            budget,
            log: (level, message) => lines.Add((level, message)),
            pollInterval: TimeSpan.FromMilliseconds(10),
            context: Context);
        return (lines, pipeline);
    }

    /// <summary>The pipeline logs from its worker thread as well as the caller's, so reads see a snapshot taken under the lock.</summary>
    private sealed class LogLines : IEnumerable<(AttachLogLevel Level, string Message)>
    {
        private readonly object _gate = new();
        private readonly List<(AttachLogLevel Level, string Message)> _items = [];

        public void Add((AttachLogLevel Level, string Message) line)
        {
            lock (_gate)
                _items.Add(line);
        }

        public IEnumerator<(AttachLogLevel Level, string Message)> GetEnumerator()
        {
            lock (_gate)
                return _items.ToList().GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NullStore : IPlaylistCookieStore
    {
        public void Set(PlaybackCookieSeed seed)
        {
        }
    }

    [Fact]
    public async Task Pipeline_OnSuccess_LogsStartSeedCountsAndEnd_WithoutLeakingAnything()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));
        var headers = new Dictionary<string, string> { ["Cookie"] = $"{CookieName}={CookieValue}; other=2" };

        // Act
        await pipeline.CreateAsync(Source, headers, _ => Task.FromResult(new byte[1]), (_, _) => Task.FromResult("source"), CancellationToken.None);

        // Assert
        var messages = lines.Select(l => l.Message).ToList();
        Assert.Contains(messages, m => m.StartsWith("AdaptiveSource create start:", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("shared jar=1, row Cookie header=2", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("AdaptiveSource create end:", StringComparison.Ordinal) && m.Contains("outcome=ok", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.Equal(AttachLogLevel.Information, l.Level));
        Assert.All(messages, m =>
        {
            foreach (var secret in Secrets)
                Assert.DoesNotContain(secret, m, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Pipeline_OnTimeout_LogsAWarning_AndTheEndLineSaysTimeout()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromMilliseconds(150));

        // Act
        await pipeline.CreateAsync(Source, null, _ => Task.FromResult(new byte[1]), (_, _) => new TaskCompletionSource<string>().Task, CancellationToken.None);

        // Assert
        var warning = Assert.Single(lines, l => l.Level == AttachLogLevel.Warning);
        Assert.StartsWith("AdaptiveSource create timed out after ", warning.Message, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Message.Contains("outcome=timeout", StringComparison.Ordinal));
        Assert.All(lines, l =>
        {
            foreach (var secret in Secrets)
                Assert.DoesNotContain(secret, l.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Pipeline_OnManifestParseFailure_NamesTheOutcomeButNotTheExceptionMessage()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));
        var failure = new InvalidOperationException($"Adaptive source failed: ManifestParseFailure {QuerySecret}");

        // Act
        await pipeline.CreateAsync(Source, null, _ => Task.FromResult(new byte[1]), (_, _) => Task.FromException<string>(failure), CancellationToken.None);

        // Assert
        Assert.Contains(lines, l => l.Message.Contains("outcome=ManifestParseFailure", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain(QuerySecret, l.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pipeline_OnAnotherError_NamesOnlyTheExceptionType()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));
        var failure = new HttpRequestException($"503 for {Source}");

        // Act
        await pipeline.CreateAsync(Source, null, _ => Task.FromException<byte[]>(failure), (_, _) => Task.FromResult("x"), CancellationToken.None);

        // Assert
        Assert.Contains(lines, l => l.Message.Contains("outcome=HttpRequestException", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.DoesNotContain(QuerySecret, l.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pipeline_WhenANewerSwitchTakesOver_LogsTheAbandonedCreate()
    {
        // Arrange
        var (lines, pipeline) = Pipeline(TimeSpan.FromSeconds(5));
        var stale = false;

        // Act
        var pending = pipeline.CreateAsync(
            Source,
            null,
            _ => Task.FromResult(new byte[1]),
            (_, _) => new TaskCompletionSource<string>().Task,
            CancellationToken.None,
            () => stale);
        await Task.Delay(60);
        stale = true;
        await pending;

        // Assert
        Assert.Contains(lines, l => l.Message.StartsWith("AdaptiveSource create abandoned after ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Message.Contains("outcome=cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pipeline_AThrowingLogger_NeverFailsTheAttach()
    {
        // Arrange
        var pipeline = new PlaylistAttachPipeline<string>(
            new NullStore(),
            null,
            TimeSpan.FromSeconds(5),
            log: (_, _) => throw new InvalidOperationException("sink closed"),
            context: Context);

        // Act
        var outcome = await pipeline.CreateAsync(Source, null, _ => Task.FromResult(new byte[1]), (_, _) => Task.FromResult("source"), CancellationToken.None);

        // Assert
        Assert.Equal(AdaptiveSourceCreateStatus.Created, outcome.Status);
    }
}
