using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using VardyParty.Hosting;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// Client#185: a real <see cref="WireProxyHost"/> raises <see cref="WireProxyHost.ExitedUnexpectedly"/> when its
/// tunnel program dies, and not when it is stopped on purpose. The program is a script that runs until told to
/// exit; the test holds the listening port the config names, as the real program would.
/// </summary>
public sealed class WireProxyHostCrashTests : IDisposable
{
    private readonly IFixture _fixture = AutoMoqFixture.Create();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-crash-test-" + Guid.NewGuid().ToString("N"));

    public WireProxyHostCrashTests() => Directory.CreateDirectory(_root);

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

    [Fact(Timeout = 30000)]
    public async Task ATunnelProgramThatExitsAfterListening_RaisesExitedUnexpectedly()
    {
        // Arrange
        var exitFlag = Path.Combine(_root, "exit");
        using var sut = new WireProxyHost(FakeProgram(exitFlag), workRoot: _root);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.ExitedUnexpectedly += () => raised.TrySetResult();
        using var listening = await StartListeningAsProgramAsync(sut);

        // Act
        File.WriteAllText(exitFlag, "");

        // Assert
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact(Timeout = 30000)]
    public async Task ADeliberateStop_DoesNotRaiseExitedUnexpectedly()
    {
        // Arrange
        using var sut = new WireProxyHost(FakeProgram(Path.Combine(_root, "exit")), workRoot: _root);
        var raised = 0;
        sut.ExitedUnexpectedly += () => Interlocked.Increment(ref raised);
        using var listening = await StartListeningAsProgramAsync(sut);

        // Act
        await sut.StopAsync();
        await Task.Delay(500);

        // Assert
        Assert.Equal(0, Volatile.Read(ref raised));
    }

    /// <summary>Starts the host and, once it has written the config, listens on the port named there.</summary>
    private async Task<TcpListener> StartListeningAsProgramAsync(WireProxyHost sut)
    {
        var starting = sut.StartAsync(Profile(), 0, CancellationToken.None);
        TcpListener? listener = null;
        for (var i = 0; i < 500 && listener is null; i++)
        {
            var config = Directory.GetFiles(_root, "wireproxy.conf", SearchOption.AllDirectories).FirstOrDefault();
            var port = config is null ? null : BindPort(config);
            if (port is { } named)
            {
                listener = new TcpListener(IPAddress.Loopback, named);
                listener.Start();
                break;
            }

            await Task.Delay(10);
        }

        await starting;
        return listener!;
    }

    private static int? BindPort(string config)
    {
        try
        {
            var match = Regex.Match(File.ReadAllText(config), @"BindAddress\s*=\s*127\.0\.0\.1:(\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : null;
        }
        catch (IOException)
        {
            return null; // still being written
        }
    }

    private string Profile()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)_fixture.Create<int>(), 32).ToArray());
        return $"[Interface]\nPrivateKey = {key}\nAddress = 192.0.2.2/32\n\n"
               + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.1:51820\n";
    }

    private string FakeProgram(string exitFlag)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_root, "tunnel.cmd");
            File.WriteAllText(script,
                $"@echo off\r\n:wait\r\nif exist \"{exitFlag}\" exit 3\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n");
            return script;
        }

        var shell = Path.Combine(_root, "tunnel.sh");
        File.WriteAllText(shell, $"#!/bin/sh\nwhile [ ! -f '{exitFlag}' ]; do sleep 0.1; done\nexit 3\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }
}