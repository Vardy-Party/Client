namespace VardyParty.Presentation;

/// <summary>A match tile's watchers: up to two names, then how many more.</summary>
public readonly record struct WatchersLine(string Names, string Extra)
{
    public static WatchersLine None { get; } = new(string.Empty, string.Empty);

    public bool IsEmpty => string.IsNullOrEmpty(Names);
}

/// <summary>The words every platform shows.</summary>
public static class PresenceWording
{
    public const string Anonymous = "another viewer";
    public const int NamesOnATile = 2;

    public static WatchersLine Watchers(IReadOnlyList<string?>? nicknames)
    {
        if (nicknames is null || nicknames.Count == 0)
        {
            return WatchersLine.None;
        }

        var names = string.Join(", ", nicknames.Take(NamesOnATile).Select(Name));
        var more = nicknames.Count - NamesOnATile;
        return new WatchersLine(names, more > 0 ? $"+{more}" : string.Empty);
    }

    public static string Notice(bool joined, string? nickname)
    {
        var name = string.IsNullOrWhiteSpace(nickname) ? "Another viewer" : nickname;
        return joined ? $"{name} joined" : $"{name} stopped watching";
    }

    private static string Name(string? nickname) =>
        string.IsNullOrWhiteSpace(nickname) ? Anonymous : nickname;
}
