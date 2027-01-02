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
        var starting = HangTheStart(rig, _ => true);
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

    /// <summary>
    /// Records the rig's tunnel starts, and makes those <paramref name="hangs"/> picks by number never become
    /// ready; the result gives the token of the first that hangs.
    /// </summary>
    private TaskCompletionSource<CancellationToken> HangTheStart(Rig rig, Func<int, bool> hangs, Func<int, bool>? fails = null)
    {
        var starting = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.GetMock<IVpnTunnelProgram>()
            .Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (string conf, int _, CancellationToken token) =>
            {
                rig.TunnelStarts.Add(conf);
                if (fails?.Invoke(rig.TunnelStarts.Count) == true)
                    throw new InvalidOperationException("tunnel failed to start");
                if (hangs(rig.TunnelStarts.Count))
                {
                    starting.TrySetResult(token);
                    await Task.Delay(Timeout.Infinite, token);
                }
            });
        return starting;
    }
}
