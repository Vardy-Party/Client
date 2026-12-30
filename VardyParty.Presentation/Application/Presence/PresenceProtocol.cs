using System.Text.Json;

namespace VardyParty.Presentation;

/// <summary>A message from the presence socket (API docs/presence.md).</summary>
public abstract record PresenceServerMessage;

/// <summary>Everyone else watching. Replaces the whole list; a null name is a viewer with no nickname.</summary>
public sealed record PresenceRosterMessage(IReadOnlyDictionary<string, IReadOnlyList<string?>> Matches)
    : PresenceServerMessage;

/// <summary>A viewer joined or left the match this device is watching.</summary>
public sealed record PresenceChangeMessage(bool Joined, string Match, string? Nickname) : PresenceServerMessage;

/// <summary>Something saved in the API (API#139): the newest version of each kind, unknown kinds included.</summary>
public sealed record PresenceChangedMessage(IReadOnlyDictionary<string, long> Versions) : PresenceServerMessage;

public static class PresenceProtocol
{
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Stop = """{"t":"stop"}""";

    public static string Watch(string match) => JsonSerializer.Serialize(new { t = "watch", match });

    /// <summary>Null for <c>pong</c> and anything not understood, so a newer API cannot break the app.</summary>
    public static PresenceServerMessage? Parse(string text)
    {
        if (string.IsNullOrEmpty(text) || text[0] != '{')
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return Text(root, "t") switch
            {
                "roster" => ParseRoster(root),
                "join" => ParseChange(root, joined: true),
                "leave" => ParseChange(root, joined: false),
                "changed" => ParseChanged(root),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PresenceRosterMessage? ParseRoster(JsonElement root)
    {
        if (!root.TryGetProperty("matches", out var matches) || matches.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var roster = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
        foreach (var match in matches.EnumerateObject())
        {
            if (match.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            roster[match.Name] = match.Value.EnumerateArray()
                .Select(name => name.ValueKind == JsonValueKind.String ? name.GetString() : null)
                .ToList();
        }

        return new PresenceRosterMessage(roster);
    }

    private static PresenceChangeMessage? ParseChange(JsonElement root, bool joined) =>
        Text(root, "match") is { Length: > 0 } match
            ? new PresenceChangeMessage(joined, match, Text(root, "nickname"))
            : null;

    private static PresenceChangedMessage? ParseChanged(JsonElement root)
    {
        if (!root.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var changed = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var kind in versions.EnumerateObject())
        {
            if (kind.Value.ValueKind == JsonValueKind.Number && kind.Value.TryGetInt64(out var version))
            {
                changed[kind.Name] = version;
            }
        }

        return new PresenceChangedMessage(changed);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
