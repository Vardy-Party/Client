using System;
using System.IO;
using System.Linq;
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
        var program = new TunnelProgramStandIn(_root);
        using var sut = new WireProxyHost(program.Path, workRoot: _root);
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.ExitedUnexpectedly += () => raised.TrySetResult();
        using var listening = await StartListeningAsProgramAsync(sut, program);

        // Act
        File.WriteAllText(program.ExitFlag, "");

        // Assert
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact(Timeout = 30000)]
    public async Task ADeliberateStop_DoesNotRaiseExitedUnexpectedly()
    {
        // Arrange
        var program = new TunnelProgramStandIn(_root);
        using var sut = new WireProxyHost(program.Path, workRoot: _root);
        var raised = 0;
        sut.ExitedUnexpectedly += () => Interlocked.Increment(ref raised);
        using var listening = await StartListeningAsProgramAsync(sut, program);

        // Act
        await sut.StopAsync();
        await Task.Delay(500);

        // Assert
        Assert.Equal(0, Volatile.Read(ref raised));
    }

    /// <summary>Starts the host with a listener that is the program's socket.</summary>
    private async Task<TunnelProgramStandIn.Listener> StartListeningAsProgramAsync(WireProxyHost sut, TunnelProgramStandIn program)
    {
        var starting = sut.StartAsync(Profile(), 0, CancellationToken.None);
        var listener = await program.ListenOnTheConfiguredPortAsync(asTheProgram: true);
        await starting;
        return listener;
    }

    private string Profile()
    {
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)_fixture.Create<int>(), 32).ToArray());
        return $"[Interface]\nPrivateKey = {key}\nAddress = 192.0.2.2/32\n\n"
               + $"[Peer]\nPublicKey = {key}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 192.0.2.1:51820\n";
    }
}
