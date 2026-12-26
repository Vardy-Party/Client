using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoFixture;
using Moq;
using VardyParty.Presentation;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>A device bringing up its own tunnel never shows as using another device's exit (#400).</summary>
public class VpnOwnTunnelNotRemoteTests
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();

    /// <summary>LocalService has this device's saved profile and no device using it.</summary>
    private static VpnSnapshot IdleProfile() =>
        new(false, true, false, "Blue Heron", "192.0.2.10:51820", null, null, null);

    [Fact]
    public async Task WhileItsOwnTunnelComesUp_NoStageNamesAnotherDevicesExit()
    {
        // Arrange
        var service = new VpnCoordinatorScenarioTests.FakeLocalService { Current = IdleProfile() };
        using var rig = new VpnCoordinatorScenarioTests.Rig(_fixture, service: service);
        var remote = new List<string>();
        void Note()
        {
            if (rig.Sut.PhaseStatus.ExitDevice is { } device)
            {
                remote.Add(device);
            }

            // What the home chip draws.
            if (rig.Sut.UsesRemoteExit
                || VpnIndicator.From(rig.Sut.ConnectionState, rig.Sut.PhaseStatus).UsesRemoteExit)
            {
                remote.Add("remote");
            }
        }

        rig.Sut.Changed += Note;
        rig.Tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<System.Threading.CancellationToken>()))
            .Callback(Note)
            .Returns(Task.CompletedTask);
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.SupplyProfileAsync(VpnCoordinatorScenarioTests.Conf());
        Note();

        // Assert
        Assert.Empty(remote);
    }

    [Fact]
    public async Task AnIdleSavedProfileIsNotAnExit()
    {
        // Arrange
        var service = new VpnCoordinatorScenarioTests.FakeLocalService { Current = IdleProfile() };
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(true);
        using var rig = new VpnCoordinatorScenarioTests.Rig(_fixture, canSupply: false, prefs: prefs, service: service);

        // Act
        await rig.Sut.RefreshAsync();

        // Assert
        Assert.Null(rig.Sut.PhaseStatus.ExitDevice);
    }
}
