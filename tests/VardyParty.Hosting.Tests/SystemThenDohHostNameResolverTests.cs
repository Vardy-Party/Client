using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VardyParty.Hosting;
using VardyParty.Ports;
using Xunit;

namespace VardyParty.Hosting.Tests;

public class SystemThenDohHostNameResolverTests
{
    [Fact]
    public async Task ResolveAsync_WhenDohEnabled_UsesCloudflareBeforeSystem()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(true);
        var expected = IPAddress.Parse("203.0.113.50");
        var doh = new Mock<IDnsOverHttpsClient>();
        doh.Setup(d => d.ResolveAsync("cdn.example.test", It.IsAny<CancellationToken>()))
            .ReturnsAsync([expected]);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var addresses = await sut.ResolveAsync("cdn.example.test");

        // Assert — DoH must win even when system DNS would also answer
        Assert.Equal([expected], addresses);
        doh.Verify(
            d => d.ResolveAsync("cdn.example.test", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ResolveAsync_WhenDohFails_AndDohEnabled_FallsBackToSystem()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(true);
        var doh = new Mock<IDnsOverHttpsClient>();
        doh.Setup(d => d.ResolveAsync("example.com", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SocketException((int)SocketError.TimedOut));
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var addresses = await sut.ResolveAsync("example.com");

        // Assert — system DNS still resolves the public host after DoH miss
        Assert.NotEmpty(addresses);
        doh.Verify(
            d => d.ResolveAsync("example.com", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ResolveAsync_LocalHost_SkipsDoh_UsesSystemOnly()
    {
        // Arrange — LAN names can only be answered by system DNS; DoH has no
        // record source for them, so it must never be consulted.
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(true);
        var doh = new Mock<IDnsOverHttpsClient>(MockBehavior.Strict);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var addresses = await sut.ResolveAsync("localhost");

        // Assert — system DNS answered loopback; strict DoH mock proves no call
        Assert.NotEmpty(addresses);
        doh.Verify(
            d => d.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("router.local")]
    [InlineData("printer.some.local")]
    public async Task ResolveAsync_UnresolvableLocalHost_SkipsDoh_AndFails(string host)
    {
        // Arrange — names only a local resolver could know; DoH must still skip them
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(true);
        var doh = new Mock<IDnsOverHttpsClient>(MockBehavior.Strict);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var ex = await Assert.ThrowsAnyAsync<SocketException>(() => sut.ResolveAsync(host));

        // Assert — surfaced a DNS failure, without ever asking DoH
        Assert.NotNull(ex);
        doh.Verify(
            d => d.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_WhenDohDisabled_DoesNotCallCloudflare()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(false);
        var doh = new Mock<IDnsOverHttpsClient>(MockBehavior.Strict);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var addresses = await sut.ResolveAsync("localhost");

        // Assert
        Assert.NotEmpty(addresses);
        doh.Verify(
            d => d.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_WhenDohDisabled_AndSystemFails_Throws()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(false);
        var doh = new Mock<IDnsOverHttpsClient>(MockBehavior.Strict);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var ex = await Assert.ThrowsAnyAsync<SocketException>(
            () => sut.ResolveAsync("no.such.host.vardyparty.test"));

        // Assert
        Assert.NotNull(ex);
        doh.Verify(
            d => d.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_LiteralIp_ReturnsWithoutLookup()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>(MockBehavior.Strict);
        var doh = new Mock<IDnsOverHttpsClient>(MockBehavior.Strict);
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var addresses = await sut.ResolveAsync("192.0.2.10");

        // Assert
        Assert.Equal([IPAddress.Parse("192.0.2.10")], addresses);
    }

    [Fact]
    public async Task ResolveAsync_WhenDohThrowsAggregate_AndSystemFails_SurfacesSocketException()
    {
        // Arrange
        var prefs = new Mock<IDnsPreferencesStore>();
        prefs.Setup(p => p.LoadDnsOverHttpsFallbackEnabled()).Returns(true);
        var doh = new Mock<IDnsOverHttpsClient>();
        doh.Setup(d => d.ResolveAsync("no.such.host.vardyparty.test", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AggregateException(
                new SocketException((int)SocketError.TimedOut),
                new SocketException((int)SocketError.TimedOut)));
        var sut = new SystemThenDohHostNameResolver(prefs.Object, doh.Object);

        // Act
        var ex = await Assert.ThrowsAnyAsync<SocketException>(
            () => sut.ResolveAsync("no.such.host.vardyparty.test"));

        // Assert — callers must see SocketException, not AggregateException
        Assert.NotNull(ex);
        Assert.IsNotType<AggregateException>(ex);
    }
}
