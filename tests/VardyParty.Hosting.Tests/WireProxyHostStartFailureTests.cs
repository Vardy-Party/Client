using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#364: the tunnel program failed to become ready and the log did not say why. A failed start now logs
/// whether the program left or hung and what it printed, without keys or addresses.
/// </summary>
public sealed class WireProxyHostStartFailureTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-start-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _key = Convert.ToBase64String(new byte[32]);

    public WireProxyHostStartFailureTests() => Directory.CreateDirectory(_root);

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

    [Theory]
    [InlineData("ERROR: dial udp 203.0.113.7:51820: unreachable", "203.0.113.7")]
    [InlineData("DEBUG: endpoint [2001:db8::1]:51820", "2001:db8")]
    [InlineData("lookup fixture-exit: no such host", "fixture-exit")]
    [InlineData("could not reach exit.fixture.example:51820", "fixture.example")]
    [InlineData("DEBUG: peer(AbCd…WxYz) - Sending handshake initiation", "AbCd")]
    [InlineData("public_key=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "0123456789abcdef")]
    [InlineData("PrivateKey = not-a-real-key", "not-a-real-key")]
    [InlineData(@"open C:\Users\fixtureperson\AppData\wireproxy.conf: denied", "fixtureperson")]
    [InlineData("invalid base64 string: c2VjcmV0LXRydW5jYXRlZA", "c2VjcmV0")]
    [InlineData("key should be 32 bytes: c2hvcnQ=", "c2hvcnQ")]
    public void Redact_RemovesKeysAddressesAndNames(string line, string secret)
    {
        // Arrange
        // (the line and the part that must not survive are the case data)

        // Act
        var safe = TunnelStartLog.Redact(line);

        // Assert
        Assert.DoesNotContain(secret, safe, StringComparison.Ordinal);
    }

    [Fact]
    public void Redact_KeepsTheReasonTimeAndFileName()
    {
        // Arrange
        const string line = "12:30:05 open wireproxy.conf: access is denied";

        // Act
        var safe = TunnelStartLog.Redact(line);

        // Assert
        Assert.Equal(line, safe);
    }

    [Theory]
    [InlineData("invalid base64 string: c2VjcmV0LXRydW5jYXRlZA")]
    [InlineData("key should be 32 bytes: c2VjcmV0LXRydW5jYXRlZA")]
    public void TheStatusAndExitText_NeverCarryARejectedKey(string line)
    {
        // Arrange
        // (the program's error is the case data)

        // Act
        var safe = WireProxyHost.SanitizeTunnelOutput(line);

        // Assert
        Assert.DoesNotContain("c2VjcmV0", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStartLog_DropsWorkerChatter()
    {
        // Arrange
        var sut = new TunnelStartLog();
        sut.Add("DEBUG: Interface up requested");

        // Act
        Enumerable.Range(1, 40).ToList().ForEach(i => sut.Add($"DEBUG: Routine: encryption worker {i} - started"));

        // Assert
        Assert.Equal("DEBUG: Interface up requested", sut.ToString());
    }

    [Fact]
    public void TheStartLog_KeepsOnlyTheLastLines()
    {
        // Arrange
        var sut = new TunnelStartLog();
        var lines = Enumerable.Range(0, 30).Select(i => $"line-{i:00}").ToList();

        // Act
        lines.ForEach(sut.Add);

        // Assert
        Assert.DoesNotContain("line-09", sut.ToString(), StringComparison.Ordinal);
        Assert.Contains("line-10", sut.ToString(), StringComparison.Ordinal);
        Assert.Contains("line-29", sut.ToString(), StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramThatNeverListens_IsLoggedAsStillRunningWithItsOutput()
    {
        // Arrange
        var logger = new RecordingLogger();
        using var sut = new WireProxyHost(HangingProgram("ERROR: bind refused for 203.0.113.7:51820"), logger, _root);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartOnAnUnansweredPortAsync(sut));

        // Assert
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("still running", warning, StringComparison.Ordinal);
        Assert.Contains("ERROR: bind refused for [address]:51820", warning, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task AProgramThatExits_IsLoggedWithItsExitCodeAndOutput()
    {
        // Arrange
        var logger = new RecordingLogger();
        using var sut = new WireProxyHost(ExitingProgram("ERROR: unable to create TUN device"), logger, _root);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartOnAnUnansweredPortAsync(sut));

        // Assert
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("exit 3", warning, StringComparison.Ordinal);
        Assert.Contains("unable to create TUN device", warning, StringComparison.Ordinal);
    }

    /// <summary>Business rule: the log that explains a failed start never carries the profile's key or server.</summary>
    [Fact(Timeout = 60000)]
    public async Task TheFailureLog_NeverCarriesTheProfilesKeyOrServer()
    {
        // Arrange
        var logger = new RecordingLogger();
        using var sut = new WireProxyHost(ExitingProgram($"ERROR: peer {_key} at 192.0.2.10:51820"), logger, _root);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartOnAnUnansweredPortAsync(sut));

        // Assert
        var warning = Assert.Single(logger.Warnings);
        Assert.DoesNotContain(_key, warning, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.10", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// Client#427: the port a never-listening program is waited for on comes from below the system's own ranges,
    /// so no other listener on this machine is given it.
    /// </summary>
    [Fact]
    public async Task TheUnansweredPort_IsBelowTheSystemsRangesAndRefusesConnections()
    {
        // Arrange
        using var client = new TcpClient();

        // Act
        var port = await UnansweredLoopbackPort.PickAsync();
        var error = await Record.ExceptionAsync(() => client.ConnectAsync(IPAddress.Loopback, port));

        // Assert
        Assert.InRange(port, UnansweredLoopbackPort.First, UnansweredLoopbackPort.Last);
        Assert.NotEqual(VpnCoordinator.WireProxyHttpPort, port);
        Assert.IsType<SocketException>(error);
    }

    [Fact]
    public async Task TheUnansweredPort_SkipsOneAnotherProgramAnswersOnEveryAddress()
    {
        // Arrange
        var held = await UnansweredLoopbackPort.PickAsync();
        using var other = new TcpListener(IPAddress.Any, held);
        other.Start();

        // Act
        var port = await UnansweredLoopbackPort.PickAsync();

        // Assert
        Assert.NotEqual(held, port);
    }

    /// <summary>
    /// Business rule: a start that must fail is waited for on a port no other listener is given. Asking for
    /// port 0 again (Client#427) puts the wait on a port from the system's own range, which fails here.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task AStartThatMustFail_IsWaitedForOnAPortNoOtherListenerIsGiven()
    {
        // Arrange
        var logger = new RecordingLogger();
        using var sut = new WireProxyHost(ExitingProgram(_fixture.Create<string>()), logger, _root);

        // Act
        await Record.ExceptionAsync(() => StartOnAnUnansweredPortAsync(sut));

        // Assert
        AssertWaitedOnAnUnansweredPort(Assert.Single(logger.Warnings));
    }

    /// <summary>
    /// End to end: Use VPN's own supply path, the real tunnel host and a program that hangs. The tunnel is
    /// started on an unanswered port whatever the coordinator asks for: 25345 can be busy, and the host
    /// then takes a port from the system's range.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task SupplyingAProfileWhoseTunnelHangs_FailsAndLogsWhatTheProgramSaid()
    {
        // Arrange
        var logger = new RecordingLogger();
        using var tunnel = new OnAnUnansweredPort(
            new WireProxyHost(HangingProgram("ERROR: waiting on the network"), logger, _root));
        var factory = _fixture.GetMock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(VpnHttpDirectory.HttpName)).Returns(() => new HttpClient());
        using var sut = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            tunnel,
            new VpnClientTransport(),
            new FixedVpnSupplyGate(true),
            NullLogger<VpnCoordinator>.Instance,
            ownRouteDialerFactory: TestOwnRoute.Refusing);

        // Act
        var error = await Record.ExceptionAsync(() => sut.SupplyProfileAsync(Profile()));

        // Assert
        Assert.False(sut.Enabled);
        Assert.Contains("did not become ready", error?.Message ?? sut.Status, StringComparison.Ordinal);
        AssertWaitedOnAnUnansweredPort(
            Assert.Single(logger.Warnings, w => w.Contains("waiting on the network", StringComparison.Ordinal)));
    }

    private async Task StartOnAnUnansweredPortAsync(WireProxyHost sut) =>
        await sut.StartAsync(Profile(), await UnansweredLoopbackPort.PickAsync(), CancellationToken.None);

    private static void AssertWaitedOnAnUnansweredPort(string warning)
    {
        var port = int.Parse(Regex.Match(warning, @"loopback port (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.InRange(port, UnansweredLoopbackPort.First, UnansweredLoopbackPort.Last);
    }

    private sealed class OnAnUnansweredPort(WireProxyHost inner) : IVpnTunnelProgram
    {
        public int HttpPort => inner.HttpPort;

        public event Action? ExitedUnexpectedly
        {
            add => inner.ExitedUnexpectedly += value;
            remove => inner.ExitedUnexpectedly -= value;
        }

        public async Task StartAsync(string conf, int httpPort, CancellationToken cancellationToken) =>
            await inner.StartAsync(conf, await UnansweredLoopbackPort.PickAsync(), cancellationToken);

        public Task StopAsync() => inner.StopAsync();

        public void Dispose() => inner.Dispose();
    }

    private string Profile() =>
        $"[Interface]\nPrivateKey = {_key}\nAddress = 192.0.2.2/32\n\n"
        + $"[Peer]\nPublicKey = {_key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.10:51820\n";

    private string HangingProgram(string line) =>
        FakeProgram($"echo {line}\r\nping -n 30 127.0.0.1 >nul\r\n", $"echo '{line}'\nexec sleep 30\n");

    private string ExitingProgram(string line) =>
        FakeProgram($"echo {line}\r\nexit 3\r\n", $"echo '{line}'\nexit 3\n");

    private string FakeProgram(string windows, string unix)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_root, "tunnel.cmd");
            File.WriteAllText(script, "@echo off\r\n" + windows);
            return script;
        }

        var shell = Path.Combine(_root, "tunnel.sh");
        File.WriteAllText(shell, "#!/bin/sh\n" + unix);
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }

    private sealed class RecordingLogger : ILogger<WireProxyHost>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
