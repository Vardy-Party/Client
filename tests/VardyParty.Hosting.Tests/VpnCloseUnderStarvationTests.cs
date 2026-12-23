using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

[CollectionDefinition(nameof(StarvedThreadPoolCollection), DisableParallelization = true)]
public sealed class StarvedThreadPoolCollection;

/// <summary>Holds every thread-pool thread until disposed, as a loaded machine can (Client#312).</summary>
internal sealed class StarvedThreadPool : IDisposable
{
    private readonly ManualResetEventSlim _release = new();
    private readonly int _minWorker;
    private readonly int _minIo;
    private readonly int _maxWorker;
    private readonly int _maxIo;

    public StarvedThreadPool()
    {
        ThreadPool.GetMinThreads(out _minWorker, out _minIo);
        ThreadPool.GetMaxThreads(out _maxWorker, out _maxIo);
        var threads = Math.Max(Environment.ProcessorCount, ThreadPool.ThreadCount);
        Assert.True(ThreadPool.SetMinThreads(1, _minIo));
        Assert.True(ThreadPool.SetMaxThreads(threads, _maxIo));
        for (var i = 0; i < threads * 4; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => _release.Wait());
        }

        while (ThreadPool.PendingWorkItemCount < threads * 3)
        {
            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        ThreadPool.SetMaxThreads(_maxWorker, _maxIo);
        ThreadPool.SetMinThreads(_minWorker, _minIo);
        _release.Set();
    }
}

[Collection(nameof(StarvedThreadPoolCollection))]
public sealed class VpnCloseUnderStarvationTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task Dispose_WhenNoPoolThreadIsFree_StillAsksTheServiceToReleaseTheClaim()
    {
        // Arrange
        var rig = new VpnCoordinatorScenarioTests.Rig(_fixture);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        var closing = new Thread(rig.Dispose);

        // Act
        using (new StarvedThreadPool())
        {
            closing.Start();
            closing.Join();
        }

        // Assert
        Assert.Equal(1, rig.Service.Disables);
        Assert.False(rig.Service.Current!.Enabled);
    }
}
