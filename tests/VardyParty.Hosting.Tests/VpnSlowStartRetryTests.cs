using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#457: a tunnel program that is slow to become ready is started again at once.</summary>
public sealed class VpnSlowStartRetryTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private int _starts;

    [Fact]
    public async Task AProgramThatIsNotReadyInTime_IsStartedAgainAtOnce()
    {
        // Arrange
        var sut = Sut(failures: 1, WireProxyHost.DidNotBecomeReady);

        // Act
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);

        // Assert
        Assert.Equal(2, _starts);
    }

    [Theory]
    [InlineData(WireProxyHost.DidNotBecomeReady, 2)] // once more, never a loop
    [InlineData(WireProxyHost.CouldNotBeStarted, 1)] // nothing a second try would change
    public async Task AStartThatKeepsFailing_GivesUp(string message, int starts)
    {
        // Arrange
        var sut = Sut(failures: 5, message);

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.Equal(message, failure.Message);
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
                throw new InvalidOperationException(WireProxyHost.DidNotBecomeReady);
            });
        sut = new TrackedVpnTunnel(inner.Object);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.Equal(1, _starts);
    }

    private TrackedVpnTunnel Sut(int failures, string message)
    {
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++_starts <= failures
                ? Task.FromException(new InvalidOperationException(message))
                : Task.CompletedTask);
        return new TrackedVpnTunnel(inner.Object);
    }
}
