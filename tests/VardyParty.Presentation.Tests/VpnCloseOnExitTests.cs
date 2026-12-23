using System;
using System.Threading;
using AutoFixture;
using Moq;
using VardyParty.Ports;
using VardyParty.Presentation;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Presentation.Tests;

/// <summary>The shape of the real coordinator: the port, and disposable.</summary>
public interface IClosableCoordinator : IVpnCoordinator, IDisposable;

public class VpnCloseOnExitTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void Run_DisposesTheCoordinatorOnAThreadOfItsOwn()
    {
        // Arrange
        var caller = Environment.CurrentManagedThreadId;
        int? disposedOn = null;
        var pooled = true;
        _fixture.GetMock<IClosableCoordinator>().Setup(d => d.Dispose()).Callback(() =>
        {
            disposedOn = Environment.CurrentManagedThreadId;
            pooled = Thread.CurrentThread.IsThreadPoolThread;
        });

        // Act
        var finished = VpnCloseOnExit.Run(_fixture.GetMock<IClosableCoordinator>().Object);

        // Assert
        Assert.True(finished);
        Assert.NotNull(disposedOn);
        Assert.NotEqual(caller, disposedOn);
        Assert.False(pooled);
    }

    [Fact]
    public void Run_WhenTheCloseHangs_ReturnsAfterTheBudget()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        _fixture.GetMock<IClosableCoordinator>().Setup(d => d.Dispose()).Callback(() => release.Wait());

        // Act
        var finished = VpnCloseOnExit.Run(_fixture.GetMock<IClosableCoordinator>().Object, TimeSpan.FromMilliseconds(50));
        release.Set();

        // Assert
        Assert.False(finished);
    }

    [Fact]
    public void Run_WhenTheCloseThrows_ReportsItAndDoesNotCrashTheApp()
    {
        // Arrange
        var failure = new InvalidOperationException("already gone");
        _fixture.GetMock<IClosableCoordinator>().Setup(d => d.Dispose()).Throws(failure);
        Exception? reported = null;

        // Act
        var finished = VpnCloseOnExit.Run(_fixture.GetMock<IClosableCoordinator>().Object, failed: ex => reported = ex);

        // Assert
        Assert.True(finished);
        Assert.Same(failure, reported);
    }

    [Fact]
    public void Run_WithNothingToClose_DoesNothing()
    {
        // Arrange
        IVpnCoordinator? coordinator = null;

        // Act
        var finished = VpnCloseOnExit.Run(coordinator);

        // Assert
        Assert.True(finished);
    }
}
