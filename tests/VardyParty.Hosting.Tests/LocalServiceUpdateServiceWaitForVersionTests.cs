using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Presentation;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Hosting.Tests;

public class LocalServiceUpdateServiceWaitForVersionTests
{
    [Fact]
    public async Task WaitForVersionAsync_BustsStaleHealthCache_SoSuccessfulApplyIsNotFalseFailure()
    {
        // Arrange
        var lan = new StaleUntilInvalidateLan(stale: "1.0.0", fresh: "1.1.0");
        var sut = CreateSut(lan);
        sut.HealthProbeTimeout = TimeSpan.FromSeconds(2);
        sut.HealthProbeInterval = TimeSpan.FromMilliseconds(40);

        string? applyFailed = null;
        sut.ApplyFailed += msg => applyFailed = msg;

        // Act
        var ok = await sut.WaitForVersionAsync("1.1.0", CancellationToken.None);

        // Assert
        Assert.True(ok);
        Assert.Null(applyFailed);
        Assert.True(lan.InvalidateCount >= 1);
    }

    [Fact]
    public async Task WaitForVersionAsync_WithoutFreshVersion_RaisesApplyFailedAndReturnsFalse()
    {
        // Arrange
        var lan = new StaleUntilInvalidateLan(stale: "1.0.0", fresh: "1.0.0");
        var sut = CreateSut(lan);
        sut.HealthProbeTimeout = TimeSpan.FromMilliseconds(200);
        sut.HealthProbeInterval = TimeSpan.FromMilliseconds(40);

        string? applyFailed = null;
        sut.ApplyFailed += msg => applyFailed = msg;

        // Act
        var ok = await sut.WaitForVersionAsync("1.1.0", CancellationToken.None);

        // Assert
        Assert.False(ok);
        Assert.Contains("1.1.0", applyFailed, StringComparison.Ordinal);
    }

    private static LocalServiceUpdateService CreateSut(ILocalLanPlayService lan) =>
        new(
            Mock.Of<IHttpClientFactory>(),
            lan,
            Mock.Of<ILocalServicePackageApplier>(),
            Options.Create(new APISettings()),
            NullLogger<LocalServiceUpdateService>.Instance);

    /// <summary>
    /// Mimics LocalLanPlayService's 120s health cache: GetDiscoveredServiceVersionAsync
    /// keeps returning the pre-apply version until InvalidateHealthCache is called.
    /// </summary>
    private sealed class StaleUntilInvalidateLan(string stale, string fresh) : ILocalLanPlayService
    {
        private bool _invalidated;

        public int InvalidateCount { get; private set; }

        public string? DiscoveredServiceVersion => _invalidated ? fresh : stale;

        public bool UsesRemoteCompute => false;

        public void InvalidateHealthCache()
        {
            InvalidateCount++;
            _invalidated = true;
        }

        public Task<string?> GetDiscoveredServiceVersionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(_invalidated ? fresh : stale);

        public Task<string?> GetServiceBaseUrlAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("http://127.0.0.1:5055");

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> SupportsPlayStreamQueryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<bool> SupportsComputeHostAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<M3U8Response?> ResolveM3U8UrlAsync(string streamUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<M3U8Response?>(null);

        public Task<M3U8Response?> ResolveM3U8UrlAsync(
            string streamUrl,
            string? playerStreamName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<M3U8Response?>(null);

        public Task<M3U8Response?> ResolveM3U8UrlAsync(
            string streamUrl,
            string? playerStreamName,
            string? resolutionStrategy,
            string? source,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<M3U8Response?>(null);
    }
}
