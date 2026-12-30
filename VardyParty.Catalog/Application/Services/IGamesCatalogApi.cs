using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// Catalog-facing games list. Hosting binds this to the same HTTP implementation
/// as stream/M3U8 calls without putting those methods on this contract.
/// </summary>
public interface IGamesCatalogApi
{
    /// <summary>
    /// An empty result means the catalogue is empty. A failed fetch throws; for example
    /// <see cref="ApiBadAnswerException"/> when the answer cannot be used (Client#465).
    /// </summary>
    Task<Dictionary<string, List<Game>>> GetAllGamesAsync(bool forceRefresh = false);
}

/// <summary>
/// Games with the change versions their response carried (Client#455). The versions travel with the
/// answer, so they count as seen only if the answer is the one shown.
/// </summary>
public sealed class GamesCatalogAnswer : Dictionary<string, List<Game>>
{
    public GamesCatalogAnswer()
    {
    }

    public GamesCatalogAnswer(IDictionary<string, List<Game>> games)
        : base(games)
    {
    }

    public IReadOnlyDictionary<string, long> Versions { get; init; } = new Dictionary<string, long>();
}
