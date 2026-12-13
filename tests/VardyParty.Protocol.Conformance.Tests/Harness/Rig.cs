using System.Net;
using System.Text.Json.Nodes;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// One binary-to-binary rig: mock Identity Provider, mock address echoes, the LocalService
/// binary, a TCP observer/fault relay in front of its HTTPS port, and Client parties that
/// learn the Server only from its real discovery reply (re-pointed through the relay).
/// </summary>
public sealed class Rig : IAsyncDisposable
{
    private readonly List<ClientParty> _parties = [];
    private readonly string _root;

    private Rig(string root, MockIdentityProvider idp, IpEcho exitEcho, IpEcho hostEcho, LocalServiceProcess server, TcpRelay relay)
    {
        _root = root;
        Idp = idp;
        ExitEcho = exitEcho;
        HostEcho = hostEcho;
        Server = server;
        Relay = relay;
        Bearer = idp.Mint();
    }

    public MockIdentityProvider Idp { get; }

    public IpEcho ExitEcho { get; }

    public IpEcho HostEcho { get; }

    public LocalServiceProcess Server { get; }

    public TcpRelay Relay { get; }

    public string Bearer { get; }

    public string Host => Server.Host.ToString();

    public static async Task<Rig> StartAsync(bool lan = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "vardy-conformance", "rig-" + Guid.NewGuid().ToString("N")[..8]);
        var idp = new MockIdentityProvider(root);
        var exitEcho = new IpEcho(IpEcho.ExitIp, "XA", "AS64500");
        var hostEcho = new IpEcho(IpEcho.HostIp, "XB", "AS64501");
        var server = await LocalServiceProcess.StartAsync(idp, hostEcho.Port, bindLan: lan && Net.LanAllowed);
        var relay = new TcpRelay(server.Host, new IPEndPoint(server.Host, server.HttpsPort));
        return new Rig(root, idp, exitEcho, hostEcho, server, relay);
    }

    /// <summary>Where the Server's egress probe goes through an Exit, mapped to the "exit side" echo.</summary>
    public (string Target, string Kind, string? To) EchoThroughExit =>
        ($"localhost:{HostEcho.Port}", "Open", $"127.0.0.1:{ExitEcho.Port}");

    /// <summary>A placeholder remote host that only exists behind the mock Exit (never resolvable directly).</summary>
    public const string RemoteEcho = "http://echo.example.invalid/json";

    public (string Target, string Kind, string? To) OriginThroughExit =>
        ("echo.example.invalid:80", "Open", $"127.0.0.1:{ExitEcho.Port}");

    /// <summary>An Exit that leaks: the probe through it reaches the Server host's own echo.</summary>
    public (string Target, string Kind, string? To) LeakingEcho =>
        ($"localhost:{HostEcho.Port}", "Open", $"127.0.0.1:{HostEcho.Port}");

    public async Task<ClientParty> ClientAsync(string platform, bool viaRelay = true, bool inProcess = false, bool start = true)
    {
        ClientParty party = inProcess ? new InProcessParty(platform) : await AgentProcess.StartAsync(platform);
        _parties.Add(party);
        await party.TokenAsync(Bearer);
        await party.ExitRulesAsync(EchoThroughExit, OriginThroughExit);
        var reply = await Server.DiscoveryReplyAsync();
        if (viaRelay)
        {
            reply = LocalServiceProcess.Rewrite(reply, r => r["httpsPort"] = Relay.Port);
        }

        await party.AnnounceAsync(Host, reply);
        if (start)
        {
            await party.StartAsync();
        }

        return party;
    }

    public async Task<JsonObject> StatusAsync() => await Server.VpnStatusAsync(Bearer);

    public async Task<JsonObject> WaitStatusAsync(Func<JsonObject, bool> condition, string what, int timeoutMs = 30000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        JsonObject last;
        do
        {
            last = await StatusAsync();
            if (condition(last))
            {
                return last;
            }

            await Task.Delay(150);
        }
        while (DateTime.UtcNow < deadline);

        throw new Xunit.Sdk.XunitException($"server never reached: {what}; last /vpn {last.ToJsonString()}\n--- server log ---\n{ClientParty.Tail(Server.Log, 40)}\n{string.Join("\n", _parties.Select(p => "--- " + p.Platform + " ---\n" + ClientParty.Tail(p.Log, 40)))}");
    }

    public static bool Flag(JsonObject status, string name) => status[name]?.GetValue<bool>() == true;

    /// <summary>A syntactically valid WireGuard profile with placeholder keys and a documentation-range endpoint.</summary>
    public static string SampleConf()
    {
        var privateKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
        return $"""
            [Interface]
            # Device: Exit Device
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 10.64.0.1

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
    }

    public static string PrivateKeyOf(string conf) =>
        conf.Split('\n').First(l => l.TrimStart().StartsWith("PrivateKey", StringComparison.Ordinal)).Split('=', 2)[1].Trim();

    public string Diagnostics() =>
        "--- server log ---\n" + ClientParty.Tail(Server.Log, 60) + "\n"
        + string.Join("\n", _parties.Select(p => "--- " + p.Platform + " ---\n" + ClientParty.Tail(p.Log, 60)));

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _parties)
        {
            try
            {
                await p.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception)
            {
            }
        }

        await Relay.DisposeAsync();
        await Server.DisposeAsync();
        ExitEcho.Dispose();
        HostEcho.Dispose();
        Idp.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception)
        {
        }
    }
}
