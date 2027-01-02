using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Unit tests for <see cref="TrackedVpnTunnel"/>: how long an exit of the tunnel program is remembered (Client#436).</summary>
public sealed class TrackedVpnTunnelTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true)] // the start is already running
    [InlineData(false)] // the start is asked for while the VPN is being turned off
    public async Task AnAbandonedStart_IsGivenUp_AndStartsWorkAgainAfterwards(bool running)
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string _, int _, CancellationToken token) => Task.Delay(Timeout.Infinite, token));
        var sut = new TrackedVpnTunnel(inner.Object);
        var earlier = running ? sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None) : null;

        // Act
        Task start;
        using (sut.AbandonStarts())
        {
            start = earlier ?? sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);
        }

        var failure = await Record.ExceptionAsync(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var after = await Record.ExceptionAsync(
            () => sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.IsType<TunnelStartAbandonedException>(failure);
        Assert.Null(after);
    }

    [Fact]
    public async Task AnExitAfterAStart_IsRememberedAndPassedOn()
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        var sut = new TrackedVpnTunnel(inner.Object);
        var raised = 0;
        sut.ExitedUnexpectedly += () => raised++;
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);

        // Act
        inner.Raise(t => t.ExitedUnexpectedly += null);

        // Assert
        Assert.True(sut.HasExited);
        Assert.Equal(1, sut.Exits);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AnExitWhileAStartIsStillRunning_IsNotForgottenWhenItFinishes()
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => inner.Raise(t => t.ExitedUnexpectedly += null))
            .Returns(Task.CompletedTask);
        var sut = new TrackedVpnTunnel(inner.Object);

        // Act
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);

        // Assert
        Assert.True(sut.HasExited);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALaterSuccessfulStartOrADeliberateStop_ForgetsTheExit(bool start)
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        var sut = new TrackedVpnTunnel(inner.Object);
        inner.Raise(t => t.ExitedUnexpectedly += null);

        // Act
        if (start)
        {
            await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);
        }
        else
        {
            await sut.StopAsync();
        }

        // Assert
        Assert.False(sut.HasExited);
    }

    [Fact]
    public async Task AnExitArrivingAfterADeliberateStop_IsNotCountedOrPassedOn()
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        var sut = new TrackedVpnTunnel(inner.Object);
        var raised = 0;
        sut.ExitedUnexpectedly += () => raised++;
        await sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None);
        await sut.StopAsync();

        // Act
        inner.Raise(t => t.ExitedUnexpectedly += null);

        // Assert
        Assert.False(sut.HasExited);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task AFailedStart_KeepsTheExit()
    {
        // Arrange
        var inner = _fixture.GetMock<IVpnTunnelProgram>();
        inner.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(_fixture.Create<string>()));
        var sut = new TrackedVpnTunnel(inner.Object);
        inner.Raise(t => t.ExitedUnexpectedly += null);

        // Act
        var failure = await Record.ExceptionAsync(() =>
            sut.StartAsync(_fixture.Create<string>(), _fixture.Create<int>(), CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(failure);
        Assert.True(sut.HasExited);
    }
}
