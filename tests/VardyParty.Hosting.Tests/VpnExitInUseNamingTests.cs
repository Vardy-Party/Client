using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#391: video info and VPN diagnostics name the profile in use. On another device's exit that is its
/// profile, never the one saved on this device.
/// </summary>
public sealed class VpnExitInUseNamingTests
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Theory]
    [InlineData("Amber Finch", "192.0.2.77")]
    [InlineData("Copper Wren", "203.0.113.9")]
    public async Task TheExitShown_IsTheProfileInUse_NotTheOneSavedHere(string inUseName, string inUseHost)
    {
        // Arrange
        var coordinator = _fixture.GetMock<IVpnCoordinator>();
        coordinator.SetupGet(c => c.Enabled).Returns(true);
        coordinator.SetupGet(c => c.ConnectionState).Returns(VpnConnectionState.Connected);
        coordinator.SetupGet(c => c.RemoteProfileInUse)
            .Returns(new VpnProfileInUse(inUseName, inUseHost + ":51820", inUseHost));
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(VpnCoordinatorScenarioTests.Conf());
        using var sut = Describer(coordinator.Object, store);

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal(inUseName, sut.Current?.DeviceName);
        Assert.Equal(inUseHost, sut.Current?.EndpointHost);
    }

    [Fact]
    public async Task OnAnotherDevicesExit_VideoInfoNamesThatProfile_AndKeepsThisDevicesOwn()
    {
        // Arrange
        var (rig, ownConf) = await AdoptingRigAsync();
        using var _ = rig;
        using var sut = Describer(rig.Sut, rig.Store);
        await rig.Sut.RefreshAsync();

        // Act
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal("Red Kite", sut.Current?.DeviceName);
        Assert.Equal("192.0.2.12", sut.Current?.EndpointHost);
        Assert.Equal(ownConf, await rig.Store.LoadAsync());
    }

    [Fact]
    public async Task OnAnotherDevicesExit_DiagnosticsNameThatProfile()
    {
        // Arrange
        var (rig, _) = await AdoptingRigAsync();
        using var owned = rig;
        rig.Service.SelfTestAnswer = new VpnSelfTestReport(true, true, null, null, null, null, null, null, []);
        var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sut.Changed += () =>
        {
            if (rig.Sut.Status.Contains("Red Kite (192.0.2.12", StringComparison.Ordinal))
            {
                named.TrySetResult();
            }
        };
        await rig.Sut.RefreshAsync();

        // Act
        await rig.Sut.RunDiagnosticsAsync();
        await named.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.DoesNotContain("Blue Heron", rig.Sut.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNameFollowsTheExit_AsItMovesToAnotherProfile()
    {
        // Arrange
        var (rig, _) = await AdoptingRigAsync();
        using var owned = rig;
        using var sut = Describer(rig.Sut, rig.Store);
        await rig.Sut.RefreshAsync();
        await sut.EnsureFreshAsync();
        rig.Service.Current = rig.Service.Current! with { ExitDevice = "Amber Finch", ServerLabel = "203.0.113.9:51820" };

        // Act
        await rig.Sut.RefreshAsync();
        await sut.EnsureFreshAsync();

        // Assert
        Assert.Equal("Amber Finch", sut.Current?.DeviceName);
        Assert.Equal("203.0.113.9", sut.Current?.EndpointHost);
    }

    [Fact]
    public async Task NamingTheExit_NeverReadsItsProfile()
    {
        // Arrange
        var (rig, _) = await AdoptingRigAsync();
        using var owned = rig;
        await rig.Sut.RefreshAsync();
        var reads = rig.Service.ProfileReads;

        // Act
        var inUse = rig.Sut.RemoteProfileInUse;

        // Assert
        Assert.Equal("Red Kite", inUse?.DeviceName);
        Assert.Equal("192.0.2.12", inUse?.EndpointHost);
        Assert.Equal(reads, rig.Service.ProfileReads);
    }

    [Fact]
    public async Task ADeviceThatUsesNoExit_HasNoRemoteProfile()
    {
        // Arrange
        using var rig = new VpnCoordinatorScenarioTests.Rig(_fixture);

        // Act
        var inUse = rig.Sut.RemoteProfileInUse;

        // Assert
        Assert.Null(inUse);
    }

    /// <summary>This device has "Blue Heron" saved; another device runs "Red Kite".</summary>
    private async Task<(VpnCoordinatorScenarioTests.Rig Rig, string OwnConf)> AdoptingRigAsync()
    {
        var own = VpnCoordinatorScenarioTests.Conf();
        var theirs = own
            .Replace("Blue Heron", "Red Kite", StringComparison.Ordinal)
            .Replace("192.0.2.10:51820", "192.0.2.12:51820", StringComparison.Ordinal);
        var service = new VpnCoordinatorScenarioTests.FakeLocalService
        {
            Current = new VpnSnapshot(
                true, true, true, "Red Kite", "192.0.2.12:51820", "192.0.2.30", 48800, "their-token", ExitCertSha256: Pin),
            ServedProfile = theirs,
        };
        var prefs = new InMemoryVpnUsePreferencesStore();
        prefs.SaveUseVpn(true);
        var store = new InMemoryVpnProfileStore();
        await store.SaveAsync(own);
        return (new VpnCoordinatorScenarioTests.Rig(_fixture, prefs: prefs, store: store, service: service), own);
    }

    private VpnExitDescriber Describer(IVpnCoordinator coordinator, IVpnProfileStore store)
    {
        // No relay list: the name and relay address must come from the profile alone.
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnExitDescriber.HttpName))
            .Throws(new InvalidOperationException("no relay list in this test"));
        return new VpnExitDescriber(factory.Object, coordinator, store, NullLogger<VpnExitDescriber>.Instance);
    }
}
