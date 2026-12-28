using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#430: another program answering on the tunnel's loopback port made a start look ready, and CONNECT
/// requests would then have gone to it. Ready now needs the started program's own output to name the request
/// sent to that port. In each test the listener takes the port after the host has chosen it, as a rival would.
/// </summary>
[Collection(UnansweredLoopbackPort.Collection)]
public sealed class WireProxyHostReadinessTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-ready-test-" + Guid.NewGuid().ToString("N"));
    private readonly TunnelProgramStandIn _program;

    public WireProxyHostReadinessTests()
    {
        Directory.CreateDirectory(_root);
        _program = new TunnelProgramStandIn(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // The killed script can hold its file a moment longer.
        }
    }

    // ---- unit ----

    [Fact(Timeout = 60000)]
    public async Task AnotherListenerOnThePort_EvenOneRepeatingTheRequest_DoesNotMakeTheStartReady()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => starting);

        // Assert
        Assert.Contains("did not become ready", error.Message, StringComparison.Ordinal);
        Assert.NotEmpty(other.Requests);
        Assert.Equal(0, sut.HttpPort);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramThatExitsWhileAnotherListenerAnswers_IsReportedAsStopped()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);

        // Act
        File.WriteAllText(_program.ExitFlag, "");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => starting);

        // Assert
        Assert.StartsWith("The WireGuard tunnel program stopped.", error.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task TheReadinessRequest_IsNewForEveryStartAndNamesNoDestination()
    {
        // Arrange
        using var sut = new WireProxyHost(_program.Path, workRoot: _root);

        // Act
        var first = await StartAsProgramAsync(sut);
        await sut.StopAsync();
        var second = await StartAsProgramAsync(sut);

        // Assert
        Assert.StartsWith(WireProxyHost.ReadyProbePrefix, first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.EndsWith(" / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n", second, StringComparison.Ordinal);
    }

    // ---- business rule: a check that fails never leaves traffic going direct ----

    [Fact(Timeout = 60000)]
    public async Task ARestartAnsweredOnlyByAnotherListener_KeepsTrafficBlocked()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using (await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true))
        {
            await supplying;
        }

        await coordinator.SetForegroundAsync(false);

        // Act
        var returning = coordinator.SetForegroundAsync(true);
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);
        await returning;

        // Assert
        Assert.NotEmpty(other.Requests);
        Assert.IsType<FailClosedDialer>(transport.CurrentDialer);
        Assert.True(coordinator.Enabled);
        Assert.Equal("VPN is on. Reconnecting (retrying).", coordinator.Status);
    }

    // ---- end to end: a supplied profile, the real host, the coordinator's state ----

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_WhenTheProgramAnswersOnItsPort_TheTunnelIsRouted()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        var transport = new VpnClientTransport();
        using var coordinator = Coordinator(tunnel, transport);

        // Act
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await supplying;

        // Assert
        Assert.True(coordinator.Enabled);
        Assert.InRange(tunnel.HttpPort, UnansweredLoopbackPort.First, UnansweredLoopbackPort.Last);
    }

    [Fact(Timeout = 60000)]
    public async Task EndToEnd_WhenOnlyAnotherListenerAnswers_UseVpnDoesNotTurnOn()
    {
        // Arrange
        using var tunnel = new OnAnUnansweredPort(new WireProxyHost(_program.Path, workRoot: _root));
        using var coordinator = Coordinator(tunnel, new VpnClientTransport());

        // Act
        var supplying = coordinator.CreateProfileSupply().SupplyProfileAsync(Profile());
        using var other = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: false);
        var error = await Record.ExceptionAsync(() => supplying);

        // Assert
        Assert.False(coordinator.Enabled);
        Assert.Contains("did not become ready", error?.Message ?? coordinator.Status, StringComparison.Ordinal);
    }

    private VpnCoordinator Coordinator(IVpnTunnelProgram tunnel, VpnClientTransport transport)
    {
        _fixture.GetMock<IVpnDirectory>()
            .Setup(d => d.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("local-service was not found."));
        _fixture.GetMock<IHttpClientFactory>()
            .Setup(f => f.CreateClient(VpnHttpDirectory.HttpName))
            .Returns(() => new HttpClient());
        return new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel,
            transport,
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);
    }

    /// <summary>Starts with a listener that is the program's socket; returns the request it was sent.</summary>
    private async Task<string> StartAsProgramAsync(WireProxyHost sut)
    {
        var starting = sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);
        using var program = await _program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await starting;
        return program.Requests[0];
    }

    private string Profile()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat(_fixture.Create<byte>(), 32).ToArray());
        return $"[Interface]\nPrivateKey = {key}\nAddress = 192.0.2.2/32\n\n"
               + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.1:51820\n";
    }
}
