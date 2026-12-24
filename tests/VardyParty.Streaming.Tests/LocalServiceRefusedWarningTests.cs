using System;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.Streaming;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Streaming.Tests;

/// <summary>Client#294: a refused local-service is not reported as "not running".</summary>
public sealed class LocalServiceRefusedWarningTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARefusedCertificate_IsNamed_WithTheResetItemOnlyWhilePinned(bool pinned, bool namesReset)
    {
        // Arrange
        const string Refusal = "The local-service certificate changed.";
        var trust = _fixture.GetMock<ILocalServiceTrust>();
        trust.SetupGet(t => t.LastRefusal).Returns(Refusal);
        trust.SetupGet(t => t.IsPinned).Returns(pinned);

        // Act
        var warning = await FirstWarning(trust.Object);

        // Assert
        Assert.StartsWith(Refusal, warning, StringComparison.Ordinal);
        Assert.Equal(namesReset, warning!.Contains("Reset trusted local-service", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNoRefusal_TheServiceIsReportedUnavailable()
    {
        // Arrange
        var trust = _fixture.GetMock<ILocalServiceTrust>();
        trust.SetupGet(t => t.LastRefusal).Returns((string?)null);

        // Act
        var warning = await FirstWarning(trust.Object);

        // Assert
        Assert.StartsWith("Local service unavailable.", warning, StringComparison.Ordinal);
    }

    private async Task<string?> FirstWarning(ILocalServiceTrust trust)
    {
        var lan = _fixture.GetMock<ILocalLanPlayService>();
        lan.Setup(service => service.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        lan.SetupGet(service => service.UsesRemoteCompute).Returns(false);
        lan.SetupGet(service => service.LastHealthStatus).Returns((System.Net.HttpStatusCode?)null);
        using var sut = new LocalLanServiceAvailabilityMonitor(
            lan.Object,
            NullLogger<LocalLanServiceAvailabilityMonitor>.Instance,
            trust);
        var warning = new TaskCompletionSource<string?>();
        using var subscription = sut.WarningStream.Subscribe(new FirstValue(warning));

        sut.Start();
        return await warning.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class FirstValue(TaskCompletionSource<string?> first) : IObserver<string?>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(string? value)
        {
            if (value is not null)
                first.TrySetResult(value);
        }
    }
}
