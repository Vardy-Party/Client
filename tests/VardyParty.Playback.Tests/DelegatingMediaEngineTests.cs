using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Playback;
using Xunit;
using VardyParty.TestSupport;

namespace VardyParty.Playback.Tests;

public class DelegatingMediaEngineTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task AttachAsync_InvokesHandler_WithUrlAndHeaders()
    {
        // Arrange
        var url = _fixture.Create<string>();
        var headerName = _fixture.Create<string>();
        var headerValue = _fixture.Create<string>();
        IReadOnlyDictionary<string, string>? capturedHeaders = null;
        string? capturedUrl = null;
        var engine = new DelegatingMediaEngine
        {
            AttachHandler = (mediaUrl, headers, _) =>
            {
                capturedUrl = mediaUrl;
                capturedHeaders = headers;
                return Task.CompletedTask;
            }
        };

        // Act
        await engine.AttachAsync(url, new Dictionary<string, string> { [headerName] = headerValue });

        // Assert
        Assert.Equal(url, capturedUrl);
        Assert.Equal(headerValue, capturedHeaders![headerName]);
    }

    [Fact]
    public void Raise_ForwardsEngineEvent()
    {
        // Arrange
        var engine = new DelegatingMediaEngine();
        MediaEngineEvent? captured = null;
        engine.EngineEvent += (_, e) => captured = e;
        var generation = _fixture.Create<long>();

        // Act
        engine.Raise(MediaEngineEvent.Ready(generation));

        // Assert
        Assert.NotNull(captured);
        Assert.Equal(MediaEngineEventKind.Ready, captured!.Kind);
        Assert.Equal(generation, captured.Generation);
    }

    [Fact]
    public async Task StopAsync_WhenNoHandler_Completes()
    {
        // Arrange
        var engine = new DelegatingMediaEngine();

        // Act
        await engine.StopAsync(CancellationToken.None);

        // Assert
        Assert.Null(engine.GetCurrentMetrics());
    }
}

public class DelegatingMediaEngineObserverTests
{
    private sealed class ThrowingObserver : IMediaEngineObserver
    {
        public int Calls { get; private set; }

        public void OnEngineEvent(MediaEngineEvent engineEvent)
        {
            Calls++;
            throw new InvalidOperationException("observer failed");
        }
    }

    [Fact]
    public void Raise_WhenTheObserverThrows_StillForwardsTheEventAndReportsTheFaultOnce()
    {
        // Arrange
        var observer = new ThrowingObserver();
        var faults = new List<Exception>();
        var engine = new DelegatingMediaEngine(observer, faults.Add);
        var forwarded = 0;
        engine.EngineEvent += (_, _) => forwarded++;

        // Act
        engine.Raise(MediaEngineEvent.Ready(1));
        engine.Raise(MediaEngineEvent.Ended(1));

        // Assert
        Assert.Equal(2, forwarded);
        Assert.Equal(2, observer.Calls);
        Assert.Single(faults);
        Assert.Equal("observer failed", faults[0].Message);
    }

    [Fact]
    public void Raise_WhenTheFaultReporterThrows_StillForwardsTheEvent()
    {
        // Arrange
        var engine = new DelegatingMediaEngine(new ThrowingObserver(), _ => throw new InvalidOperationException("reporter failed"));
        var forwarded = 0;
        engine.EngineEvent += (_, _) => forwarded++;

        // Act
        engine.Raise(MediaEngineEvent.Ready(1));

        // Assert
        Assert.Equal(1, forwarded);
    }
}
