using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Playback.Tests;

public sealed class PresencePictureSignalTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public void AWorkingStream_RaisesPictureConfirmed_EvenWhenAListenerThrows()
    {
        // Arrange
        var host = _fixture.GetMock<IPlaybackCommandHost>();
        var seen = 0;
        Action faulty = () => throw new InvalidOperationException();
        Action count = () => seen++;
        PlaybackRecoverySignals.PictureConfirmed += faulty;
        PlaybackRecoverySignals.PictureConfirmed += count;

        // Act
        try
        {
            PlaybackCommandExecutor.Apply(new PlaybackCommand(ReportWorking: true), host.Object);
        }
        finally
        {
            PlaybackRecoverySignals.PictureConfirmed -= faulty;
            PlaybackRecoverySignals.PictureConfirmed -= count;
        }

        // Assert
        Assert.True(seen >= 1);
        host.Verify(h => h.ReportWorking(), Times.Once);
        host.Verify(h => h.NotifyApplyFailed(It.IsAny<Exception>()), Times.Never);
    }
}
