using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// Client#381: Android 10 and later refuses to run a copy of the tunnel program from app storage, and the
/// refusal left the screen on "connecting". CI cannot reproduce SELinux; a file that is not a program
/// stands in for the operating system refusing to start it.
/// </summary>
public sealed class WireProxyHostAndroidLaunchTests : IDisposable
{
    private static readonly string FakeKey = Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());

    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-launch-test-" + Guid.NewGuid().ToString("N"));

    public WireProxyHostAndroidLaunchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string FakeConf() =>
        $"[Interface]\nPrivateKey = {FakeKey}\nAddress = 10.99.0.7/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = {FakeKey}\nEndpoint = 192.0.2.1:51820\n";

    private string NotAProgram()
    {
        var path = Path.Combine(_root, "libwireproxy.so");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        return path;
    }

    // ---- unit ----

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ACopyIsStaged_OnlyOnAndroidBeforeVersion10(bool android, bool tenOrLater, bool expected)
    {
        // Arrange
        // The facts are the parameters.

        // Act
        var stages = WireProxyHost.StagesLaunchCopy(android, tenOrLater);

        // Assert
        Assert.Equal(expected, stages);
    }

    [Fact]
    public async Task AProgramTheSystemWillNotRun_FailsInPlainWords_AndLeavesNoConfigBehind()
    {
        // Arrange
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(work);
        using var sut = new WireProxyHost(NotAProgram(), workRoot: work);

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartAsync(FakeConf(), 0, CancellationToken.None));

        // Assert
        Assert.Equal(WireProxyHost.CouldNotBeStarted, failure.Message);
        Assert.IsType<System.ComponentModel.Win32Exception>(failure.InnerException);
        Assert.Empty(Directory.GetFiles(work, "*.conf", SearchOption.AllDirectories));
    }

    // ---- business rule ----

    [Fact]
    public void OnAndroid10AndLater_TheShippedFileItselfIsRun_AndNothingIsCopied()
    {
        // Arrange
        var shipped = NotAProgram();
        var work = Path.Combine(_root, "run");

        // Act
        var launched = WireProxyHost.PrepareLaunchBinary(
            shipped, work, WireProxyHost.StagesLaunchCopy(isAndroid: true, isAndroid10OrLater: true));

        // Assert
        Assert.Equal(shipped, launched);
        Assert.False(File.Exists(Path.Combine(work, "wireproxy")));
    }

    [Fact]
    public async Task BackFromTheBackground_WhenTheProgramCannotStart_VpnIsNotLeftConnecting()
    {
        // Arrange
        var refused = false;
        var tunnel = _fixture.GetMock<IVpnTunnelProgram>();
        tunnel.Setup(t => t.StartAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => refused
                ? Task.FromException(new InvalidOperationException(WireProxyHost.CouldNotBeStarted))
                : Task.CompletedTask);
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        var transport = new VpnClientTransport();
        using var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel.Object,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
        await coordinator.CreateProfileSupply().SupplyProfileAsync(FakeConf());
        await coordinator.SetForegroundAsync(false);
        refused = true;

        // Act
        await coordinator.SetForegroundAsync(true);

        // Assert
        Assert.Equal(VpnPhase.Off, coordinator.PhaseStatus.Phase);
        Assert.Equal(WireProxyHost.CouldNotBeStarted, coordinator.Status);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
    }

    // ---- end to end: a chosen profile, the real host, the coordinator's state ----

    [Fact]
    public async Task EndToEnd_WhenTheProgramCannotStart_VpnIsNotLeftConnecting_AndSaysWhy()
    {
        // Arrange
        var work = Path.Combine(_root, "work");
        Directory.CreateDirectory(work);
        using var host = new WireProxyHost(NotAProgram(), workRoot: work);
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(VpnLocalServiceReachability.MarkUnreachable(new InvalidOperationException("local-service was not found.")));
        using var coordinator = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            host,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        await coordinator.CreateProfileSupply().SupplyProfileAsync(FakeConf());

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Equal(WireProxyHost.CouldNotBeStarted, coordinator.Status);
        Assert.Equal(VpnPhase.Off, coordinator.PhaseStatus.Phase);
    }
}
