using System.Reflection;
using System.Text.RegularExpressions;
using VardyParty.Protocol.Conformance.Tests.Harness;
using HarnessCatalogue = VardyParty.Protocol.Conformance.Tests.Harness.Catalogue;

namespace VardyParty.Protocol.Conformance.Tests.CatalogueChecks;

/// <summary>
/// Keeps the spec, the shared scenario catalogue and the implemented scenarios in step,
/// and keeps the spec pure (no real hosts, products or platforms).
/// </summary>
[Trait("Category", "Conformance")]
[Trait("Layer", "catalogue")]
public sealed partial class CatalogueTests
{
    private static readonly string Spec =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "protocol", "vpn-localservice-protocol.md"));

    [GeneratedRegex(@"\*\*((?:CLI|SRV)-[A-Z0-9]+-\d{2}) (?:MUST|SHOULD|MAY)")]
    private static partial Regex RuleDefinition();

    [GeneratedRegex(@"\b(?:CLI|SRV)-[A-Z0-9]+-\d{2}\b")]
    private static partial Regex RuleReference();

    private static IReadOnlySet<string> SpecRules =>
        RuleDefinition().Matches(Spec).Select(m => m.Groups[1].Value).ToHashSet();

    private static IReadOnlyList<string> CatalogueRules =>
        HarnessCatalogue.Json["rules"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();

    private static IEnumerable<(string Scenario, MethodInfo Method)> ImplementedScenarios()
    {
        foreach (var type in typeof(CatalogueTests).Assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var id = ScenarioIdOf(method);
                if (id is not null)
                {
                    yield return (id, method);
                }
            }
        }
    }

    /// <summary>The scenario ID a test passes to Catalogue.RunAsync, read from its IL string table.</summary>
    private static string? ScenarioIdOf(MethodInfo method)
    {
        if (method.GetCustomAttributes().All(a => a is not FactAttribute))
        {
            return null;
        }

        var body = method.GetMethodBody()?.GetILAsByteArray();
        if (body is null)
        {
            return null;
        }

        for (var i = 0; i + 4 < body.Length; i++)
        {
            if (body[i] != 0x72)
            {
                continue; // ldstr
            }

            try
            {
                var literal = method.Module.ResolveString(BitConverter.ToInt32(body, i + 1));
                if (literal.StartsWith("B2B-", StringComparison.Ordinal))
                {
                    return literal;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }

    private static IReadOnlySet<string> TraitRules(MethodInfo method) =>
        method.CustomAttributes
            .Where(a => a.AttributeType == typeof(TraitAttribute) && (string?)a.ConstructorArguments[0].Value == "Protocol")
            .Select(a => (string)a.ConstructorArguments[1].Value!)
            .ToHashSet();

    [Fact]
    public void EveryRuleDefinedInTheSpecIsInTheCatalogue()
    {
        // Arrange
        // Act
        var missing = SpecRules.Except(CatalogueRules).Order().ToList();

        // Assert
        Assert.True(missing.Count == 0, "spec rules missing from scenarios.json: " + string.Join(", ", missing));
    }

    [Fact]
    public void EveryCatalogueRuleIsDefinedInTheSpec_AndListedOnce()
    {
        // Arrange
        // Act
        var unknown = CatalogueRules.Except(SpecRules).Order().ToList();

        // Assert
        Assert.True(unknown.Count == 0, "catalogue rules not defined in the spec: " + string.Join(", ", unknown));
        Assert.Equal(CatalogueRules.Count, CatalogueRules.Distinct().Count());
    }

    [Fact]
    public void EveryRuleReferencedInTheSpecIsDefined()
    {
        // Arrange
        // Act
        var undefined = RuleReference().Matches(Spec).Select(m => m.Value).Distinct().Except(SpecRules).Order().ToList();

        // Assert
        Assert.True(undefined.Count == 0, "spec references undefined rules: " + string.Join(", ", undefined));
    }

    [Fact]
    public void EveryScenarioRuleIsACatalogueRule()
    {
        // Arrange
        var known = CatalogueRules.ToHashSet();

        // Act
        foreach (var scenario in HarnessCatalogue.Json["scenarios"]!.AsArray())
        {
            var id = scenario!["id"]!.GetValue<string>();
            var rules = HarnessCatalogue.RulesOf(id);

            // Assert
            Assert.True(rules.Count > 0, id + " names no rule");
            Assert.All(rules, r => Assert.True(known.Contains(r), id + " names unknown rule " + r));
            Assert.Contains(scenario["clients"]!.GetValue<string>(), HarnessCatalogue.Json["clients"]!.AsObject().Select(kv => kv.Key));
        }
    }

    [Fact]
    public void EveryCatalogueScenarioIsImplemented_AndEveryImplementedScenarioIsCatalogued()
    {
        // Arrange
        var catalogued = HarnessCatalogue.Json["scenarios"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToHashSet();

        // Act
        var implemented = ImplementedScenarios().Select(s => s.Scenario).ToHashSet();

        // Assert
        Assert.True(catalogued.SetEquals(implemented),
            "not implemented: " + string.Join(", ", catalogued.Except(implemented))
            + "; not catalogued: " + string.Join(", ", implemented.Except(catalogued)));
    }

    [Fact]
    public void EveryScenarioTestCarriesExactlyTheCatalogueRulesAsProtocolTraits()
    {
        // Arrange
        // Act
        foreach (var (scenario, method) in ImplementedScenarios())
        {
            var traits = TraitRules(method);
            var rules = HarnessCatalogue.RulesOf(scenario).ToHashSet();

            // Assert
            Assert.True(traits.SetEquals(rules),
                $"{scenario} ({method.Name}): traits [{string.Join(", ", traits.Order())}] vs catalogue [{string.Join(", ", rules.Order())}]");
        }
    }

    [Theory]
    [InlineData(@"\b[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:com|net|org|io|tv|me|co|uk|ie|app|dev|gg|live|stream|to)\b")]
    [InlineData(@"(?i)\b(?:mullvad|auth0|wireguard|cloudflare|android|windows|linux|macos|ios|chrome|chromium|playwright|facebook|youtube|reddit|google|kestrel|maui)\b")]
    [InlineData(@"(?i)\b(?:incident|yesterday|last week|we saw|users? reported|on the tv)\b")]
    [InlineData(@"\b(?!(?:10|127|192\.0\.2|198\.51\.100|203\.0\.113|0)\.)\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b")]
    public void TheSpecIsPureProtocol(string forbidden)
    {
        // Arrange
        // Act
        var hits = Regex.Matches(Spec, forbidden).Select(m => m.Value).Distinct().ToList();

        // Assert
        Assert.True(hits.Count == 0, "spec mentions: " + string.Join(", ", hits));
    }

    [Fact]
    public void TheCatalogueClientGroupsMatchTheHarnessPlatforms()
    {
        // Arrange
        var clients = HarnessCatalogue.Json["clients"]!.AsObject();

        // Act
        var all = clients["all"]!.AsArray().Select(c => c!.GetValue<string>());
        var focusKeyed = clients["focus-keyed"]!.AsArray().Select(c => c!.GetValue<string>());

        // Assert
        Assert.Equal(HarnessCatalogue.ClientPlatforms, all);
        Assert.Equal(HarnessCatalogue.FocusKeyedPlatforms, focusKeyed);
    }
}
