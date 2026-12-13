using System;
using System.Collections.Generic;
using AutoFixture;
using Moq;
using VardyParty.Kernel;
using VardyParty.Playback;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

public class PlaybackDiagnosticsFactoryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void CreateEngine_WhenTheSamplerIsRegistered_HandsItEveryEngineFact()
    {
        // Arrange
        var lines = new List<string>();
        using var sampler = new PlaybackDiagnosticsSampler(lines.Add, interval: TimeSpan.FromHours(1));
        var services = _fixture.GetMock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(PlaybackDiagnosticsSampler))).Returns(sampler);
        var missing = 0;

        // Act
        var engine = PlaybackDiagnostics.CreateEngine(services.Object, onObserverFault: null, onSamplerMissing: () => missing++);
        engine.Raise(MediaEngineEvent.Ready(1));
        sampler.Sample();

        // Assert
        Assert.Equal(0, missing);
        Assert.NotEmpty(lines);
    }

    [Fact]
    public void CreateEngine_WhenTheSamplerIsNotRegistered_SaysSoOnceAndStillReturnsAnEngine()
    {
        // Arrange
        var services = _fixture.GetMock<IServiceProvider>();
        services.Setup(s => s.GetService(It.IsAny<Type>())).Returns((object?)null);
        var missing = 0;

        // Act
        var engine = PlaybackDiagnostics.CreateEngine(services.Object, onObserverFault: null, onSamplerMissing: () => missing++);

        // Assert
        Assert.NotNull(engine);
        Assert.Equal(1, missing);
    }

    [Fact]
    public void CreateEngine_WhenTheContainerIsNotReady_SaysSoAndStillReturnsAnEngine()
    {
        // Arrange
        var missing = 0;

        // Act
        var engine = PlaybackDiagnostics.CreateEngine(null, onObserverFault: null, onSamplerMissing: () => missing++);

        // Assert
        Assert.NotNull(engine);
        Assert.Equal(1, missing);
    }

    [Fact]
    public void CreateEngine_WhenTheContainerThrows_ReportsTheFaultAndStillReturnsAnEngine()
    {
        // Arrange
        var boom = new InvalidOperationException(_fixture.Create<string>());
        var services = _fixture.GetMock<IServiceProvider>();
        services.Setup(s => s.GetService(It.IsAny<Type>())).Throws(boom);
        Exception? seen = null;

        // Act
        var engine = PlaybackDiagnostics.CreateEngine(services.Object, onObserverFault: ex => seen = ex);

        // Assert
        Assert.NotNull(engine);
        Assert.Same(boom, seen);
    }
}
