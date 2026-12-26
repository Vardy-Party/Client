using Microsoft.Extensions.DependencyInjection;
using VardyParty.Hosting;
using VardyParty.Ports;
using VardyParty.Streaming;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Without this wiring stream testing would silently never give way to playback (#402).</summary>
public sealed class PlaybackStrainRegistrationTests
{
    [Fact]
    public void TheStrainSink_IsTheResolversThrottle()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVardyParty();
        using var provider = services.BuildServiceProvider();

        // Act
        var sink = provider.GetRequiredService<IPlaybackStrainSink>();

        // Assert
        Assert.Same(provider.GetRequiredService<ResolverRaceThrottle>(), sink);
    }
}
