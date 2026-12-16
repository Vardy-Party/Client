using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace VardyParty.Hosting.Tests;

/// <summary>
/// The coordinator probes the route it installs by dialing through it. A real
/// <see cref="WireProxyDialer"/> would connect to a wireproxy that happens to run on the developer's
/// machine (the Windows Client's own tunnel listens on the same default port) and mark routes verified
/// by accident. Tests get a dialer that refuses; tests that need a reachable route set their own.
/// </summary>
internal static class NoRealTunnelDialsInTests
{
    [ModuleInitializer]
    internal static void Install() =>
        VpnCoordinator.ProbeDialerOverride = dialer => dialer is WireProxyDialer ? new RefusingDialer() : dialer;

    private sealed class RefusingDialer : IVpnDialer
    {
        public Task<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new IOException("tests never dial a real tunnel"));
    }
}
