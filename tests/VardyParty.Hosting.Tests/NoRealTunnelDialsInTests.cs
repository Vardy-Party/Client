using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AutoFixture;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.Ports;
using VardyParty.TestSupport;
using Xunit;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The dialer factory every test coordinator is built with. A real <see cref="WireProxyDialer"/> would
/// connect to a wireproxy that happens to run on the developer's machine (the Windows Client's own tunnel
/// listens on the same default port) and mark routes verified by accident. Tests that need a reachable
/// route pass their own factory; every other test gets this one, which refuses.
/// </summary>
internal static class TestOwnRoute
{
    internal static readonly Func<int, IVpnDialer> Refusing = _ => new RefusingDialer();

    internal sealed class RefusingDialer : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new IOException("tests never dial a real tunnel"));
    }
}

/// <summary>
/// Protects the developer's machine: no test may reach the real wireproxy port. There is one seam, the
/// coordinator's dialer factory, and these tests fail if production grows a second way to build a tunnel
/// dialer, or if a test builds a coordinator without passing the seam.
/// </summary>
public sealed class NoRealTunnelDialsInTests
{
    private const int RealWireProxyPort = 25345;

    // Built from pieces so this file does not contain the construction text it searches for.
    private const string Construction = "new " + "VpnCoordinator(";

    private readonly IFixture _fixture = AutoMoqFixture.Create();

    [Fact]
    public async Task ACoordinatorBuiltWithTheTestSeam_NeverInstallsOrDialsARealWireProxyDialer()
    {
        // Arrange
        var transport = new VpnClientTransport();
        using var sut = new VpnCoordinator(
            _fixture.GetMock<IVpnDirectory>().Object,
            _fixture.GetMock<IVpnExitHost>().Object,
            _fixture.GetMock<IVpnCarrierHost>().Object,
            _fixture.GetMock<IVpnTunnelProgram>().Object,
            logger: NullLogger<VpnCoordinator>.Instance,
            transport: transport,
            ownRouteDialerFactory: TestOwnRoute.Refusing)
        {
            RouteProbeBackoff = TimeSpan.Zero,
        };
        sut._activeLocalTunnelPort = RealWireProxyPort;
        sut.SetEnabledFlag(true, "this device's tunnel is up");

        // Act
        await sut.UseOwnTunnelRoute(RealWireProxyPort);

        // Assert
        Assert.NotNull(transport.CurrentDialer);
        Assert.IsNotType<WireProxyDialer>(transport.CurrentDialer);
        Assert.IsNotType<WireProxyDialer>(sut.CreateOwnTunnelDialer(RealWireProxyPort));
        Assert.Equal(VpnConnectionState.Reconnecting, sut.ConnectionState);
    }

    [Fact]
    public void EveryCoordinatorBuiltInATestPassesTheDialerSeam()
    {
        // Arrange
        var root = RepositoryRoot();
        var testSources = Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(NotBuildOutput)
            .ToList();

        // Act
        var withoutTheSeam = new List<string>();
        foreach (var file in testSources)
        {
            var text = File.ReadAllText(file);
            var start = 0;
            while ((start = text.IndexOf(Construction, start, StringComparison.Ordinal)) >= 0)
            {
                var call = CallText(text, start + Construction.Length - 1);
                if (!call.Contains("ownRouteDialerFactory", StringComparison.Ordinal))
                {
                    var line = text.AsSpan(0, start).Count('\n') + 1;
                    withoutTheSeam.Add($"{Path.GetFileName(file)}:{line}");
                }

                start += Construction.Length;
            }
        }

        // Assert
        Assert.Empty(withoutTheSeam);
    }

    [Fact]
    public void ProductionBuildsATunnelDialerInExactlyOnePlace_SoTheSeamCoversEveryDial()
    {
        // Arrange
        var root = RepositoryRoot();
        var productionSources = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(NotBuildOutput)
            .Where(f => !f.StartsWith(Path.Combine(root, "tests") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Act
        var sites = productionSources
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"new\s+WireProxyDialer\s*\("))
            .Select(Path.GetFileName)
            .ToList();

        // Assert
        Assert.Equal(["VpnCoordinator.cs"], sites);
    }

    /// <summary>The text of the argument list that opens at <paramref name="open"/>, string literals skipped.</summary>
    private static string CallText(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                var verbatim = i > 0 && text[i - 1] == '@' || i > 1 && text[i - 1] == '$' && text[i - 2] == '@';
                i++;
                while (i < text.Length)
                {
                    if (text[i] == '\\' && !verbatim)
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == '"')
                    {
                        if (verbatim && i + 1 < text.Length && text[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        break;
                    }

                    i++;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return text.Substring(open, i - open + 1);
            }
        }

        return text[open..];
    }

    private static bool NotBuildOutput(string path) =>
        !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root (global.json) was not found.");
    }
}
