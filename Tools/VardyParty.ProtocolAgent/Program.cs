using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using VardyParty.Hosting;
using VardyParty.ProtocolAgent;

// Usage: VardyParty.ProtocolAgent --platform <android-tv|android|windows|linux> --data <dir>
// Then one JSON command per stdin line; one JSON reply per stdout line ({"ok":...}).
// Logs go to stderr.
var platform = Arg("--platform") ?? "linux";
var data = Arg("--data") ?? Path.Combine(Path.GetTempPath(), "vardy-protocol-agent", Guid.NewGuid().ToString("N"));
var profile = VpnPlatformProfile.FromName(platform)
    ?? throw new ArgumentException("unknown platform " + platform);

await using var host = new ProtocolClientHost(profile, data, new StderrLoggerProvider());
var stdout = Console.Out;
await stdout.WriteLineAsync(new JsonObject { ["ok"] = true, ["ready"] = profile.Name }.ToJsonString());
await stdout.FlushAsync();
string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line))
    {
        continue;
    }

    JsonObject reply;
    try
    {
        var command = JsonNode.Parse(line)!.AsObject();
        if (command["op"]?.GetValue<string>() == "quit")
        {
            break;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        reply = await host.HandleAsync(command, timeout.Token);
    }
    catch (Exception ex)
    {
        reply = new JsonObject { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
    }

    await stdout.WriteLineAsync(reply.ToJsonString());
    await stdout.FlushAsync();
}

string? Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

internal sealed class StderrLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class StderrLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            Console.Error.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {logLevel.ToString()[..4]} {category.Split('.')[^1]}: {text}{(exception is null ? "" : " | " + exception.Message)}");
        }
    }
}
