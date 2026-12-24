using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using VardyParty.MauiServices;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.HomeUi.Tests;

/// <summary>Client#185: a secure storage that fails is logged, without the profile, and never breaks the caller.</summary>
public sealed class MauiVpnProfileStoreTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task StorageThatFails_IsLoggedForEachCall_AndNeverThrows()
    {
        // Arrange
        var log = new StorageLog();
        var sut = new MauiVpnProfileStore(log);
        var profile = _fixture.Create<string>();

        // Act
        var loaded = await sut.LoadAsync();
        await sut.SaveAsync(profile);
        await sut.ClearAsync();

        // Assert
        Assert.Null(loaded);
        Assert.Equal(3, log.Lines.Count);
        Assert.All(log.Lines, line => Assert.DoesNotContain(profile, line, StringComparison.Ordinal));
    }

    private sealed class StorageLog : ILogger<MauiVpnProfileStore>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}