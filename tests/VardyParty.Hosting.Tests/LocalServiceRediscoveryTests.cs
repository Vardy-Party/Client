using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The adapter the Home view model uses to look for the local-service after a trust reset. It borrows a
/// short-lived (transient) play client; what it forgets and learns is the app-wide state behind
/// <see cref="V2HarvestHub"/> (a singleton), so the registration is part of the contract.
/// </summary>
public class LocalServiceRediscoveryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void AddVardyPartyHttpClients_RegistersTheAdapterAndOneAppWideHub()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddVardyPartyHttpClients();

        // Assert
        var adapter = Assert.Single(services, d => d.ServiceType == typeof(ILocalServiceRediscovery));
        Assert.Equal(ServiceLifetime.Singleton, adapter.Lifetime);
        Assert.Equal(typeof(LocalServiceRediscovery), adapter.ImplementationType);
        var hub = Assert.Single(services, d => d.ServiceType == typeof(V2HarvestHub));
        Assert.Equal(ServiceLifetime.Singleton, hub.Lifetime);
    }

    [Theory]
    [InlineData("https://192.168.1.20:5020", true)]
    [InlineData(null, false)]
    [InlineData("  ", false)]
    public async Task RediscoverAsync_RunsAFreshDiscoveryOnAPlayClientFromItsOwnScope_AndReportsWhetherOneAnswered(string? url, bool expected)
    {
        // Arrange
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(p => p.RediscoverAsync(It.IsAny<CancellationToken>())).ReturnsAsync(url);
        var scopes = new CountingScopeFactory(play.Object);
        var sut = new LocalServiceRediscovery(scopes, NullLogger<LocalServiceRediscovery>.Instance);

        // Act
        var found = await sut.RediscoverAsync();

        // Assert
        Assert.Equal(expected, found);
        Assert.Equal(1, scopes.ScopesCreated);
        Assert.Equal(1, scopes.ScopesDisposed);
        play.Verify(p => p.RediscoverAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RediscoverAsync_EachCallBorrowsItsOwnScope()
    {
        // Arrange
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(p => p.RediscoverAsync(It.IsAny<CancellationToken>())).ReturnsAsync("https://192.168.1.20:5020");
        var scopes = new CountingScopeFactory(play.Object);
        var sut = new LocalServiceRediscovery(scopes, NullLogger<LocalServiceRediscovery>.Instance);

        // Act
        await sut.RediscoverAsync();
        await sut.RediscoverAsync();

        // Assert
        Assert.Equal(2, scopes.ScopesCreated);
        Assert.Equal(2, scopes.ScopesDisposed);
    }

    [Fact]
    public async Task RediscoverAsync_WhenTheCallerCancels_ThrowsAndStillDisposesTheScope()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var play = _fixture.GetMock<ILocalLanPlayService>();
        play.Setup(p => p.RediscoverAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token => Task.FromCanceled<string?>(token));
        var scopes = new CountingScopeFactory(play.Object);
        var sut = new LocalServiceRediscovery(scopes, NullLogger<LocalServiceRediscovery>.Instance);
        cts.Cancel();

        // Act
        var exception = await Record.ExceptionAsync(() => sut.RediscoverAsync(cts.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.Equal(1, scopes.ScopesDisposed);
    }

    private sealed class CountingScopeFactory(ILocalLanPlayService play) : IServiceScopeFactory
    {
        public int ScopesCreated { get; private set; }

        public int ScopesDisposed { get; private set; }

        public IServiceScope CreateScope()
        {
            ScopesCreated++;
            return new Scope(this, play);
        }

        private sealed class Scope(CountingScopeFactory owner, ILocalLanPlayService play) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(play);

            public void Dispose() => owner.ScopesDisposed++;

            private sealed class Provider(ILocalLanPlayService play) : IServiceProvider
            {
                public object? GetService(Type serviceType) =>
                    serviceType == typeof(ILocalLanPlayService) ? play : null;
            }
        }
    }
}
