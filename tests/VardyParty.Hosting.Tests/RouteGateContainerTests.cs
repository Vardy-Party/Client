using System;
using AutoFixture;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.Hosting;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#189: the route gate reads the VPN wish through the app's own registrations. A head whose container gave
/// the switching service or the warm cache no connection would turn the gate off without any other test noticing.
/// </summary>
public sealed class RouteGateContainerTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void TheAppContainer_GivesTheSwitchingServiceAndTheWarmCacheTheRoute()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVardyParty();
        services.AddVardyPartyHttpClients();
        using var provider = services.BuildServiceProvider();
        var connection = provider.GetRequiredService<LocalServiceConnection>();
        connection.WantsVpn = false;
        var switching = provider.GetRequiredService<IStreamSwitchingService>();
        var cache = provider.GetRequiredService<WarmPlaybackUrlCache>();
        var row = _fixture.Build<EnrichedStream>().Create();
        cache.PutUntil(row, new M3U8Response { Url = "https://cdn.example.com/a.m3u8", ResolvedUnderVpn = true },
            DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow);

        // Act
        var wish = switching.CurrentWantsVpn;
        var served = cache.TryTake(row, DateTimeOffset.UtcNow, out _);

        // Assert
        Assert.False(wish);
        Assert.False(served);
    }
}