using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using VardyParty.Hosting;
using VardyParty.ProtocolAgent;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>A Client under test: the protocol agent as its own process, or the same host in-process.</summary>
public abstract class ClientParty : IAsyncDisposable
{
    protected ClientParty(string platform) => Platform = platform;

    public string Platform { get; }

    public abstract string Log { get; }

    public abstract Task<JsonObject> SendAsync(JsonObject command);

    public abstract ValueTask DisposeAsync();

    /// <summary>Ends the Client abruptly (process killed): no release, carrier drops.</summary>
    public abstract Task KillAsync();

    public async Task<JsonObject> OkAsync(JsonObject command)
    {
        var reply = await SendAsync(command);
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            throw new Xunit.Sdk.XunitException($"{Platform} {command.ToJsonString()} failed: {reply.ToJsonString()}\n--- client log ---\n{Tail(Log)}");
        }

        return reply;
    }

    public Task<JsonObject> AnnounceAsync(string host, string replyJson) =>
        OkAsync(new JsonObject { ["op"] = "announce", ["host"] = host, ["json"] = replyJson });

    public Task<JsonObject> TokenAsync(string? bearer) => OkAsync(new JsonObject { ["op"] = "token", ["value"] = bearer });

    public Task<JsonObject> DiscoverAsync() => OkAsync(new JsonObject { ["op"] = "discover" });

    public Task<JsonObject> StartAsync() => OkAsync(new JsonObject { ["op"] = "start" });

    public Task<JsonObject> SupplyAsync(string conf) => OkAsync(new JsonObject { ["op"] = "supply", ["conf"] = conf });

    public Task<JsonObject> VpnAsync(bool on) => OkAsync(new JsonObject { ["op"] = "vpn", ["on"] = on });

    public Task<JsonObject> ForegroundAsync(bool on) => OkAsync(new JsonObject { ["op"] = "foreground", ["value"] = on });

    public Task<JsonObject> StateAsync() => OkAsync(new JsonObject { ["op"] = "state" });

    public Task<JsonObject> RequestAsync(string path, string method = "GET", JsonNode? body = null) =>
        SendAsync(new JsonObject { ["op"] = "request", ["path"] = path, ["method"] = method, ["body"] = body });

    public Task<JsonObject> ExitRulesAsync(params (string Target, string Kind, string? To)[] rules) =>
        OkAsync(new JsonObject
        {
            ["op"] = "exit",
            ["clear"] = true,
            ["rules"] = new JsonArray(rules.Select(r => (JsonNode)new JsonObject { ["target"] = r.Target, ["kind"] = r.Kind, ["to"] = r.To }).ToArray())
        });

    public Task<JsonObject> FetchAsync(string url) => SendAsync(new JsonObject { ["op"] = "fetch", ["url"] = url });

    public Task<JsonObject> TunnelAsync(JsonObject change)
    {
        change["op"] = "tunnel";
        return OkAsync(change);
    }

    public async Task<JsonObject> WaitAsync(string field, JsonNode equals, int timeoutMs = 30000)
    {
        var reply = await SendAsync(new JsonObject { ["op"] = "wait", ["field"] = field, ["equals"] = equals, ["timeoutMs"] = timeoutMs });
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            throw new Xunit.Sdk.XunitException($"{Platform}: {reply["error"]} (state {reply.ToJsonString()})\n--- client log ---\n{Tail(Log)}");
        }

        return reply;
    }

    public static string Tail(string text, int lines = 60)
    {
        var all = text.Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }
}

/// <summary>The protocol agent binary, one process per Client.</summary>
public sealed class AgentProcess : ClientParty
{
    private readonly Process _process;
    private readonly StringBuilder _log = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _data;

    private AgentProcess(string platform, Process process, string data) : base(platform)
    {
        _process = process;
        _data = data;
    }

    public override string Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    public static string LocateAgent()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "VardyParty.ProtocolAgent.dll");
        if (File.Exists(local))
        {
            return local;
        }

        throw new FileNotFoundException("VardyParty.ProtocolAgent.dll not next to the tests");
    }

    public static async Task<AgentProcess> StartAsync(string platform)
    {
        var data = Path.Combine(Path.GetTempPath(), "vardy-conformance", "agent-" + platform + "-" + Guid.NewGuid().ToString("N")[..8]);
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(LocateAgent());
        psi.ArgumentList.Add("--platform");
        psi.ArgumentList.Add(platform);
        psi.ArgumentList.Add("--data");
        psi.ArgumentList.Add(data);
        var process = Process.Start(psi)!;
        var agent = new AgentProcess(platform, process, data);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (agent._log)
                {
                    agent._log.AppendLine(e.Data);
                }
            }
        };
        process.BeginErrorReadLine();
        var ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (ready is null || !ready.Contains("\"ready\"", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("agent did not start: " + ready + "\n" + agent.Log);
        }

        return agent;
    }

    public override async Task<JsonObject> SendAsync(JsonObject command)
    {
        await _gate.WaitAsync();
        try
        {
            if (_process.HasExited)
            {
                return new JsonObject { ["ok"] = false, ["error"] = "agent exited" };
            }

            await _process.StandardInput.WriteLineAsync(command.ToJsonString());
            await _process.StandardInput.FlushAsync();
            var line = await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(150));
            return line is null
                ? new JsonObject { ["ok"] = false, ["error"] = "agent closed stdout" }
                : JsonNode.Parse(line)!.AsObject();
        }
        finally
        {
            _gate.Release();
        }
    }

    public override Task KillAsync()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }

        return _process.WaitForExitAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                await _process.StandardInput.WriteLineAsync("""{"op":"quit"}""");
                await _process.StandardInput.FlushAsync();
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
        }
        catch (Exception)
        {
            await KillAsync();
        }

        _process.Dispose();
        try
        {
            Directory.Delete(_data, true);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>The same Client host in the test process (E2E layer, debuggable).</summary>
public sealed class InProcessParty : ClientParty
{
    private readonly ProtocolClientHost _host;
    private readonly StringBuilder _log = new();
    private readonly string _data;

    public InProcessParty(string platform) : base(platform)
    {
        _data = Path.Combine(Path.GetTempPath(), "vardy-conformance", "inproc-" + platform + "-" + Guid.NewGuid().ToString("N")[..8]);
        _host = new ProtocolClientHost(VpnPlatformProfile.FromName(platform)!, _data, new BufferLoggerProvider(_log));
    }

    public ProtocolClientHost Host => _host;

    public override string Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    public override async Task<JsonObject> SendAsync(JsonObject command)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            return await _host.HandleAsync(command, cts.Token);
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
        }
    }

    public override Task KillAsync() => _host.DisposeAsync().AsTask();

    public override async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        try
        {
            Directory.Delete(_data, true);
        }
        catch (Exception)
        {
        }
    }

    private sealed class BufferLoggerProvider(StringBuilder sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new L(sink, categoryName.Split('.')[^1]);

        public void Dispose()
        {
        }

        private sealed class L(StringBuilder sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink)
                {
                    sink.AppendLine($"{DateTime.UtcNow:HH:mm:ss.fff} {category}: {formatter(state, exception)}");
                }
            }
        }
    }
}
