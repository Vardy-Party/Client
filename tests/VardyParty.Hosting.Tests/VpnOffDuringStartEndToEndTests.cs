using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>Client#559: turning Use VPN off, or leaving the app, while the tunnel program hangs in its start.</summary>
public sealed partial class VpnProfileSwitchTests
{
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task UseVpnOff_WhileTheTunnelStartHangs_IsSavedAndGoesDirectWithoutWaiting()
    {
        // Arrange
        var preferences = new InMemoryVpnUsePreferencesStore();
        var rig = NewRig(preferences: preferences);
        var starting = HangTheStart();
        var on = rig.Sut.SupplyProfileAsync(Conf("Famed Toucan"));
        var start = await starting.Task.WaitAsync(Promptly);

        // Act
        await rig.Sut.SetEnabledAsync(false).WaitAsync(Promptly);
        await on.WaitAsync(Promptly);

        // Assert
        Assert.True(start.IsCancellationRequested);
        Assert.False(preferences.LoadUseVpn());
        Assert.False(rig.Sut.Enabled);
        Assert.Null(rig.Transport.CurrentDialer);
    }

    /// <summary>Makes the tunnel program never become ready; the result gives the token of its first start.</summary>
    private TaskCompletionSource<CancellationToken> HangTheStart()
    {
        var starting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, int _, CancellationToken token) =>
            {
                starting.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            });
        return starting;
    }
}
