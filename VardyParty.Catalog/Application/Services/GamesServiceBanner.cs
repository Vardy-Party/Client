namespace VardyParty.Catalog;

/// <summary>
/// Banner text the catalog publishes on <see cref="IEnrichedGameService.ErrorStream"/>
/// for failures that are not an HTTP status. The catalog knows nothing about
/// the VPN, so the text is the generic one; the presentation layer, which does
/// know, may reword <see cref="Unreachable"/> (see <c>HomeViewModel</c>).
/// </summary>
public static class GamesServiceBanner
{
    /// <summary>The Games API could not be reached (network failure or timeout).</summary>
    public const string Unreachable = "Can't reach the games service. Check your connection.";
}
