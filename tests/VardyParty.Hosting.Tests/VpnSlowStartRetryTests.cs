using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#457: a tunnel program that is slow to become ready is started again at once.</summary>
public sealed class VpnSlowStartRetryTests
{
    // Fictional: nothing here reaches a program.
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private int _starts;

    [Fact]
    public async Task AProgramThatIsNotReadyInTime_IsStartedAgainAtOnce_AndSaidSo()
    {
        // Arrange
        var logger = _fixture.GetMock<ILogger>();
        var sut = Sut(failures: 1, new TunnelNotReadyException(), logger.Object);

        // Act
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);

        // Assert
        Assert.Equal(2, _starts);
        Assert.Contains(logger.Invocations, i => i.Arguments[2].ToString()!.Contains("starting it once more", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, 2)] // not ready: once more, never a loop
    [InlineData(false, 1)] // anything else, even in the same words: a second try would change nothing
    public async Task AStartThatKeepsFailing_GivesUp(bool notReady, int starts)
    {
        // Arrange
        var thrown = notReady
            ? new TunnelNotReadyException()
            : new InvalidOperationException(new TunnelNotReadyException().Message);
        var sut = Sut(failures: 5, thrown);

        // Act
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.Same(thrown, failure);
        Assert.Equal(starts, _starts);
    }

    [Fact]
    public async Task ATunnelStoppedWhileItWasSlow_IsNotStartedAgain()
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        TrackedVpnTunnel? sut = null;
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                _starts++;
                await sut!.StopAsync();
                throw new TunnelNotReadyException();
            });
        sut = new TrackedVpnTunnel(inner.Object);

        // Act
        await Assert.ThrowsAsync<TunnelNotReadyException>(
            () => sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.Equal(1, _starts);
    }

    [Fact]
    public async Task ASecondTry_GoesToTheProgramsShorterOne()
    {
        // Arrange
        var inner = new SlowProgramWithItsOwnRetry();
        var sut = new TrackedVpnTunnel(inner);

        // Act
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);

        // Assert
        Assert.Equal((1, 1), (inner.Starts, inner.Retries));
    }

    private sealed class SlowProgramWithItsOwnRetry : IVpnTunnelProgram, IVpnTunnelRetry
    {
        public int Starts { get; private set; }

        public int Retries { get; private set; }

        public int HttpPort => 0;

        public event Action? ExitedUnexpectedly
        {
            add { }
            remove { }
        }

        public Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken)
        {
            Starts++;
            return Task.FromException(new TunnelNotReadyException());
        }

        public Task RetryStartAsync(string conf, int httpPort, CancellationToken cancellationToken)
        {
            Retries++;
            return Task.CompletedTask;
        }

        public Task StopAsync() => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private TrackedVpnTunnel Sut(int failures, InvalidOperationException thrown, ILogger? logger = null)
    {
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++_starts <= failures
                ? Task.FromException(thrown)
                : Task.CompletedTask);
        return new TrackedVpnTunnel(inner.Object, logger);
    }
}
