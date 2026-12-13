using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// The shared scenario catalogue (docs/protocol/conformance/scenarios.json, keyed by rule
/// ID) and the per-platform result matrix written under TestResults/conformance/.
/// </summary>
public static class Catalogue
{
    public static readonly string[] ClientPlatforms = ["android-tv", "android", "windows", "linux"];

    public static readonly string[] FocusKeyedPlatforms = ["android-tv", "android"];

    public static IEnumerable<object[]> AllClients => ClientPlatforms.Select(p => new object[] { p });

    public static IEnumerable<object[]> FocusKeyed => FocusKeyedPlatforms.Select(p => new object[] { p });

    public static IEnumerable<object[]> DesktopClients => ClientPlatforms.Except(FocusKeyedPlatforms).Select(p => new object[] { p });

    public static string ServerOs =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : RuntimeInformation.OSDescription;

    private static readonly Lazy<JsonObject> CatalogueJson = new(() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "protocol", "scenarios.json")))!.AsObject());

    public static JsonObject Json => CatalogueJson.Value;

    public static JsonObject Scenario(string id) =>
        Json["scenarios"]!.AsArray().OfType<JsonObject>().FirstOrDefault(s => s["id"]!.GetValue<string>() == id)
        ?? throw new InvalidOperationException("scenario " + id + " is not in the catalogue");

    public static IReadOnlyList<string> RulesOf(string id) =>
        Scenario(id)["rules"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();

    private static readonly object Gate = new();

    public static string ResultsDirectory
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("CONFORMANCE_RESULTS")
                ?? Path.Combine(AppContext.BaseDirectory, "TestResults", "conformance");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Runs one catalogue scenario for one platform and records the verdict.</summary>
    public static async Task RunAsync(string scenarioId, string platform, Func<Task> body, string? skip = null)
    {
        var rules = RulesOf(scenarioId);
        skip ??= LocalServiceProcess.MissingBinaryReason();
        if (skip is not null)
        {
            Record(scenarioId, platform, rules, "skipped", skip);
            return;
        }

        try
        {
            await body();
            Record(scenarioId, platform, rules, "pass", null);
        }
        catch (Exception ex)
        {
            Record(scenarioId, platform, rules, "fail", ex.Message.Split('\n')[0]);
            throw;
        }
    }

    private static void Record(string scenario, string platform, IReadOnlyList<string> rules, string verdict, string? detail)
    {
        lock (Gate)
        {
            var line = new JsonObject
            {
                ["server"] = ServerOs,
                ["client"] = platform,
                ["scenario"] = scenario,
                ["rules"] = new JsonArray(rules.Select(r => (JsonNode)r).ToArray()),
                ["verdict"] = verdict,
                ["detail"] = detail,
                ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            var file = Path.Combine(ResultsDirectory, $"results-{ServerOs}.jsonl");
            File.AppendAllText(file, line.ToJsonString() + "\n");
            WriteMatrix();
        }
    }

    /// <summary>
    /// Rule ID x (server OS / client platform) matrix from every results file in the folder
    /// (copy another OS's results-*.jsonl in to merge). A cell fails if any scenario carrying
    /// the rule failed there, passes if at least one passed, else shows skipped.
    /// </summary>
    public static void WriteMatrix()
    {
        var rows = new List<JsonObject>();
        foreach (var f in Directory.GetFiles(ResultsDirectory, "results-*.jsonl"))
        {
            foreach (var l in File.ReadAllLines(f).Where(l => l.Length > 0))
            {
                rows.Add(JsonNode.Parse(l)!.AsObject());
            }
        }

        // Latest verdict per (server, client, scenario).
        var latest = rows
            .GroupBy(r => (S: r["server"]!.GetValue<string>(), C: r["client"]!.GetValue<string>(), Sc: r["scenario"]!.GetValue<string>()))
            .Select(g => g.Last())
            .ToList();
        var columns = latest.Select(r => r["server"]!.GetValue<string>() + "/" + r["client"]!.GetValue<string>()).Distinct().OrderBy(c => c).ToList();
        var ruleIds = Json["rules"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
        var md = new StringBuilder();
        md.AppendLine("# Protocol conformance matrix");
        md.AppendLine();
        md.AppendLine("Binary-to-binary scenarios (LocalService binary on the server OS, protocol agent per client platform). `pass` = every scenario carrying the rule passed; `FAIL` = at least one failed; `skip` = only skipped; blank = no binary scenario for that rule (covered by business-rule tests; see notes.md).");
        md.AppendLine();
        md.AppendLine("| Rule | " + string.Join(" | ", columns) + " |");
        md.AppendLine("|---|" + string.Concat(columns.Select(_ => "---|")));
        var json = new JsonObject();
        foreach (var rule in ruleIds)
        {
            var cells = new List<string>();
            var ruleJson = new JsonObject();
            foreach (var col in columns)
            {
                var hits = latest.Where(r =>
                    r["server"]!.GetValue<string>() + "/" + r["client"]!.GetValue<string>() == col
                    && r["rules"]!.AsArray().Any(x => x!.GetValue<string>() == rule)).ToList();
                var cell = hits.Count == 0 ? ""
                    : hits.Any(h => h["verdict"]!.GetValue<string>() == "fail") ? "FAIL"
                    : hits.Any(h => h["verdict"]!.GetValue<string>() == "pass") ? "pass"
                    : "skip";
                cells.Add(cell);
                if (cell.Length > 0)
                {
                    ruleJson[col] = cell;
                }
            }

            json[rule] = ruleJson;
            md.AppendLine($"| {rule} | " + string.Join(" | ", cells) + " |");
        }

        md.AppendLine();
        md.AppendLine("## Scenarios");
        md.AppendLine();
        md.AppendLine("| Scenario | " + string.Join(" | ", columns) + " |");
        md.AppendLine("|---|" + string.Concat(columns.Select(_ => "---|")));
        foreach (var sc in latest.Select(r => r["scenario"]!.GetValue<string>()).Distinct().OrderBy(s => s))
        {
            var cells = columns.Select(col =>
            {
                var hit = latest.FirstOrDefault(r => r["scenario"]!.GetValue<string>() == sc
                    && r["server"]!.GetValue<string>() + "/" + r["client"]!.GetValue<string>() == col);
                return hit is null ? "" : hit["verdict"]!.GetValue<string>();
            });
            md.AppendLine($"| {sc} | " + string.Join(" | ", cells) + " |");
        }

        File.WriteAllText(Path.Combine(ResultsDirectory, "matrix.md"), md.ToString());
        File.WriteAllText(Path.Combine(ResultsDirectory, "matrix.json"), json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
