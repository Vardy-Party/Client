using VardyParty.Kernel;

namespace VardyParty.Presentation;

/// <summary>
/// How a match is named to the presence hub (API docs/presence.md): the raw API
/// league, home and away names, lower-cased. Never the BBC display names, so two
/// devices with different enrichment still name the same match the same way.
/// </summary>
public static class PresenceMatchKey
{
    /// <summary>The API ignores anything longer.</summary>
    public const int MaxLength = 300;

    public static string? For(Game? game)
    {
        if (game is null || string.IsNullOrWhiteSpace(game.Home) || string.IsNullOrWhiteSpace(game.Away))
        {
            return null;
        }

        var key = $"{(game.ApiLeague ?? string.Empty).Trim()}|{game.Home.Trim()}|{game.Away.Trim()}"
            .ToLowerInvariant();
        return key.Length > MaxLength ? null : key;
    }
}
