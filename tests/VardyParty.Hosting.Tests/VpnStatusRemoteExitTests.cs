using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The menu's VPN status says whose exit is in use (#398), and does not stay on "verifying"
/// when the handshake finishes after the traffic check gave up.
/// </summary>
public class VpnStatusRemoteExitTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    private static VpnSnapshot OtherDeviceExit() =>
        new(true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token",
            ExitCertSha256: new string('A', 64));

    [Theory]
    [InlineData("Red Kite", "VPN is on. Using another device's exit: Red Kite.")]
    [InlineData(null, "VPN is on. Using another device's exit.")]
    public void AnAdoptedExit_IsNamedAsAnotherDevices(string? device, string expected)
    {
        // Arrange

        // Act
        var status = VpnCoordinator.AdoptedExitStatus(device);

        // Assert
        Assert.Equal(expected, status);
    }

    [Theory]
    [InlineData("Blue Heron", "VPN is on. This device is the exit: Blue Heron.")]
    [InlineData(null, "VPN is on. This device is the exit.")]
    public void ThisDevicesExit_IsNamedAsItsOwn(string? device, string expected)
    {
        // Arrange

        // Act
        var status = VpnCoordinator.ExitStatus(device);

        // Assert
        Assert.Equal(expected, status);
    }

    [Fact]
    public async Task WhenTheOtherDeviceGoes_TheStatusChangesFromItsExitToThisOne()
    {
        // Arrange
        var service = new VpnCoordinatorScenarioTests.FakeLocalService { Current = OtherDeviceExit() };
        using var rig = new VpnCoordinatorScenarioTests.Rig(_fixture, service: service);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await rig.Sut.RefreshAsync();
        var whileSharing = rig.Sut.Status;

        // Act: its claim stops being ready and the grace passes.
        service.Current = OtherDeviceExit() with { ExitReady = false, TunnelToken = null };
        await rig.Sut.RefreshAsync();
        rig.Time.Advance(VpnCoordinator.StaleClaimGrace + TimeSpan.FromSeconds(1));
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Equal("VPN is on. Using another device's exit: Red Kite.", whileSharing);
        Assert.StartsWith("VPN is on. This device is the exit", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandshakeThatFinishesAfterTheTrafficCheckGaveUp_IsCheckedAgain()
    {
        // Arrange: the tunnel passes nothing until the handshake is done.
        var dialer = new SwitchableDialer();
        using var rig = new VpnCoordinatorScenarioTests.Rig(_fixture, ownRoute: _ => dialer);
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        await Until(() => dialer.Dials >= VpnCoordinator.RouteProbeAttempts);
        var before = rig.Sut.ConnectionState;

        // Act
        dialer.Open = true;
        await Until(() =>
        {
            rig.Sut.OnTunnelStageReached(VpnPhase.HandshakeComplete);
            return rig.Sut.ConnectionState == VpnConnectionState.Connected;
        });

        // Assert
        Assert.Equal(VpnConnectionState.Reconnecting, before);
        Assert.Equal(VpnConnectionState.Connected, rig.Sut.ConnectionState);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
            await Task.Delay(10);
    }

    private sealed class SwitchableDialer : IVpnDialer
    {
        private int _dials;

        public volatile bool Open;

        public int Dials => Volatile.Read(ref _dials);

        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _dials);
            return Open
                ? Task.FromResult<Stream>(new MemoryStream())
                : Task.FromException<Stream>(new IOException("no handshake yet"));
        }
    }
}
