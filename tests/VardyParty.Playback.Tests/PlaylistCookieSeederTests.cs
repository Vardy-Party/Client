using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using AutoFixture;
using Moq;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

/// <summary>
/// What goes into the engine's own cookie store before it downloads variant and audio playlists:
/// the jar's cookies for the manifest URL (domain, path, secure, expiry honoured by the jar), any
/// row <c>Cookie</c> header, never an expired or nameless one, never reported by value.
/// </summary>
public class PlaylistCookieSeederTests
{
    private static readonly Uri Manifest = new("https://stream.fictional-gate.test/live/oak/index.m3u8");

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private (Mock<IPlaylistCookieStore> Mock, List<PlaybackCookieSeed> Seen) Store()
    {
        var seen = new List<PlaybackCookieSeed>();
        var mock = _fixture.GetMock<IPlaylistCookieStore>();
        mock.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Callback<PlaybackCookieSeed>(seen.Add);
        return (mock, seen);
    }

    private static List<Cookie> JarFor(Uri uri, params (Uri From, string SetCookie)[] responses)
    {
        var jar = new CookieContainer();
        foreach (var (from, header) in responses)
            jar.SetCookies(from, header);
        return jar.GetCookies(uri).Cast<Cookie>().ToList();
    }

    [Fact]
    public void Seed_WithTheTwoCookiesOfASessionGate_SeedsBoth()
    {
        // Arrange — cookieCheck from the 302 hop, then hlsSession from the checked request.
        var redirected = new Uri("https://stream.fictional-gate.test/live/oak/index.m3u8?cookieCheck=1");
        var jar = JarFor(
            redirected,
            (Manifest, "cookieCheck=1; Path=/; HttpOnly"),
            (redirected, "hlsSession=s-123; Path=/; HttpOnly; Secure"));
        var (store, seen) = Store();

        // Act
        var result = PlaylistCookieSeeder.Seed(redirected, null, jar, store.Object);

        // Assert
        Assert.Equal(new PlaylistCookieSeedResult(2, 0), result);
        Assert.Equal(new[] { "cookieCheck", "hlsSession" }, seen.Select(s => s.Name).Order().ToArray());
        var session = seen.Single(s => s.Name == "hlsSession");
        Assert.Equal("s-123", session.Value);
        Assert.Equal("stream.fictional-gate.test", session.Domain);
        Assert.Equal("/", session.Path);
        Assert.True(session.Secure);
        Assert.True(session.HttpOnly);
    }

    [Fact]
    public void Seed_AParentDomainCookie_IsSeededWithoutTheLeadingDot()
    {
        // Arrange
        var jar = JarFor(Manifest, (Manifest, "shared=1; Domain=fictional-gate.test; Path=/"));
        var (store, seen) = Store();

        // Act
        PlaylistCookieSeeder.Seed(Manifest, null, jar, store.Object);

        // Assert
        Assert.Equal("fictional-gate.test", Assert.Single(seen).Domain);
    }

    [Fact]
    public void Seed_ACookieOfASiblingSubdomain_IsNotSeeded()
    {
        // Arrange — the jar only returns cookies that match the manifest host.
        var sibling = new Uri("https://other.fictional-gate.test/x");
        var jar = JarFor(Manifest, (sibling, "mine=1; Path=/"));
        var (store, seen) = Store();

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, null, jar, store.Object);

        // Assert
        Assert.Equal(0, result.Total);
        Assert.Empty(seen);
    }

    [Fact]
    public void Seed_ACookieForAnotherPath_IsNotSeeded()
    {
        // Arrange
        var jar = JarFor(Manifest, (Manifest, "vodonly=1; Path=/vod"), (Manifest, "live=1; Path=/live"));
        var (store, seen) = Store();

        // Act
        PlaylistCookieSeeder.Seed(Manifest, null, jar, store.Object);

        // Assert
        var only = Assert.Single(seen);
        Assert.Equal("live", only.Name);
        Assert.Equal("/live", only.Path);
    }

    [Fact]
    public void Seed_AnExpiredCookie_IsNotSeeded()
    {
        // Arrange
        var expired = new Cookie("old", "1", "/", "stream.fictional-gate.test") { Expired = true };
        var fresh = new Cookie("new", "2", "/", "stream.fictional-gate.test");
        var (store, seen) = Store();

        // Act
        PlaylistCookieSeeder.Seed(Manifest, null, [expired, fresh], store.Object);

        // Assert
        Assert.Equal("new", Assert.Single(seen).Name);
    }

    [Fact]
    public void Seed_AHostWithAPort_SeedsTheHostWithoutThePort()
    {
        // Arrange
        var withPort = new Uri("https://stream.fictional-gate.test:8443/live/index.m3u8");
        var (store, seen) = Store();
        var headers = new Dictionary<string, string> { ["Cookie"] = "sid=1" };

        // Act
        PlaylistCookieSeeder.Seed(withPort, headers, null, store.Object);

        // Assert
        Assert.Equal("stream.fictional-gate.test", Assert.Single(seen).Domain);
    }

    [Fact]
    public void Seed_ARowCookieHeader_SeedsEachPairAsASessionCookieOfTheHost()
    {
        // Arrange
        var headers = new Dictionary<string, string> { ["cookie"] = "a=1; b=two; c=3" };
        var (store, seen) = Store();

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, headers, null, store.Object);

        // Assert
        Assert.Equal(3, result.Seeded);
        Assert.All(seen, s =>
        {
            Assert.Equal("stream.fictional-gate.test", s.Domain);
            Assert.Equal("/", s.Path);
            Assert.True(s.Secure);
            Assert.False(s.HttpOnly);
        });
        Assert.Equal("two", seen.Single(s => s.Name == "b").Value);
    }

    [Fact]
    public void Seed_AnHttpManifest_SeedsNonSecureCookies()
    {
        // Arrange
        var http = new Uri("http://stream.fictional-gate.test/live/index.m3u8");
        var (store, seen) = Store();

        // Act
        PlaylistCookieSeeder.Seed(http, new Dictionary<string, string> { ["Cookie"] = "a=1" }, null, store.Object);

        // Assert
        Assert.False(Assert.Single(seen).Secure);
    }

    [Theory]
    [InlineData("novalue")]
    [InlineData("=x")]
    [InlineData(";;;")]
    [InlineData("  ")]
    [InlineData("")]
    public void Seed_AMalformedRowCookieHeader_SeedsNothing(string header)
    {
        // Arrange
        var (store, seen) = Store();

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, new Dictionary<string, string> { ["Cookie"] = header }, null, store.Object);

        // Assert
        Assert.Equal(0, result.Total);
        Assert.Empty(seen);
    }

    [Fact]
    public void Seed_AMixedRowCookieHeader_KeepsOnlyTheWellFormedPairs()
    {
        // Arrange
        var (store, seen) = Store();
        var headers = new Dictionary<string, string> { ["Cookie"] = "novalue; =x; ok=1; ; also=2=3" };

        // Act
        PlaylistCookieSeeder.Seed(Manifest, headers, null, store.Object);

        // Assert
        Assert.Equal(new[] { "also", "ok" }, seen.Select(s => s.Name).Order().ToArray());
        Assert.Equal("2=3", seen.Single(s => s.Name == "also").Value);
    }

    [Fact]
    public void Seed_ACookieInBothTheRowHeaderAndTheJar_SeedsTheJarsFresherValueOnce()
    {
        // Arrange
        var jar = JarFor(Manifest, (Manifest, "hlsSession=fresh; Path=/"));
        var headers = new Dictionary<string, string> { ["Cookie"] = "hlsSession=stale; extra=1" };
        var (store, seen) = Store();

        // Act
        PlaylistCookieSeeder.Seed(Manifest, headers, jar, store.Object);

        // Assert
        Assert.Equal(2, seen.Count);
        Assert.Equal("fresh", seen.Single(s => s.Name == "hlsSession").Value);
    }

    [Fact]
    public void Seed_WithNothingToSeed_NeverTouchesTheStore()
    {
        // Arrange
        var (store, _) = Store();

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, null, null, store.Object);

        // Assert
        Assert.Equal(new PlaylistCookieSeedResult(0, 0), result);
        store.Verify(s => s.Set(It.IsAny<PlaybackCookieSeed>()), Times.Never);
    }

    [Fact]
    public void Seed_AHugeValue_IsPassedThrough_AndARefusalOnlyCostsThatCookie()
    {
        // Arrange — a store that refuses an oversize value must still take the others.
        var huge = new string('x', 100_000);
        var cookies = new List<Cookie>
        {
            new("big", huge, "/", "stream.fictional-gate.test"),
            new("small", "1", "/", "stream.fictional-gate.test")
        };
        var accepted = new List<string>();
        var store = _fixture.GetMock<IPlaylistCookieStore>();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>()))
            .Callback<PlaybackCookieSeed>(seed =>
            {
                if (seed.Value.Length > 4096)
                    throw new ArgumentException("value too long");
                accepted.Add(seed.Name);
            });

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, null, cookies, store.Object);

        // Assert
        Assert.Equal(new PlaylistCookieSeedResult(1, 1), result);
        Assert.Equal(new[] { "small" }, accepted);
    }

    [Fact]
    public void Seed_AStoreThatRefusesEverything_ReportsFailuresAndNeverThrows()
    {
        // Arrange
        var store = _fixture.GetMock<IPlaylistCookieStore>();
        store.Setup(s => s.Set(It.IsAny<PlaybackCookieSeed>())).Throws(new InvalidOperationException("closed"));
        var headers = new Dictionary<string, string> { ["Cookie"] = "a=1; b=2" };

        // Act
        var result = PlaylistCookieSeeder.Seed(Manifest, headers, null, store.Object);

        // Assert
        Assert.Equal(new PlaylistCookieSeedResult(0, 2), result);
    }

    [Fact]
    public void Seed_ANullStoreOrManifest_IsRejected()
    {
        // Arrange
        var store = _fixture.GetMock<IPlaylistCookieStore>().Object;

        // Act
        var noStore = Record.Exception(() => PlaylistCookieSeeder.Seed(Manifest, null, null, null!));
        var noManifest = Record.Exception(() => PlaylistCookieSeeder.Seed(null!, null, null, store));

        // Assert
        Assert.IsType<ArgumentNullException>(noStore);
        Assert.IsType<ArgumentNullException>(noManifest);
    }

    [Theory]
    [InlineData("a=1; b=2", 2)]
    [InlineData("a=1;b=2;", 2)]
    [InlineData("  a = 1 ;  b = 2  ", 2)]
    [InlineData(null, 0)]
    public void ParseCookieHeader_SplitsOnSemicolonsAndTrims(string? header, int expected)
    {
        // Arrange

        // Act
        var pairs = PlaybackCookieSeeds.ParseCookieHeader(header).ToList();

        // Assert
        Assert.Equal(expected, pairs.Count);
        Assert.All(pairs, p => Assert.Equal(p.Name.Trim(), p.Name));
    }
}
