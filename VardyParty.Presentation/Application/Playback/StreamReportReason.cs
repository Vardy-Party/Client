namespace VardyParty.Presentation;

/// <summary>Why a viewer reports a stream (Client#40). The label is both the button text and the reason sent.</summary>
public static class StreamReportReason
{
    public const string WrongMatch = "Wrong match";
    public const string KeepsBuffering = "Keeps buffering";
    public const string DoesntPlay = "Doesn't play";

    /// <summary>In the order the player menus show them.</summary>
    public static IReadOnlyList<string> All { get; } = [WrongMatch, KeepsBuffering, DoesntPlay];
}