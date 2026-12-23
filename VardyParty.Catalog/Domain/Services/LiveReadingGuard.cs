using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// Stops a live match going backwards (Client#296). Each BBC poll can be answered with an older copy of the page,
/// so a reading from an earlier point of the match than one already shown is dropped whole: minute, score and
/// status stay as they were. A score that falls while the minute moves on (a disallowed goal) is kept. A source
/// that keeps reporting the earlier point for <see cref="HoldLimit"/> is believed: the later reading was wrong.
/// </summary>
public sealed class LiveReadingGuard
{
    public static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(10);

    // Positions order the points of a match: minute * 1000 plus stoppage, with half time and full time around them.
    private const int HalfTime = 45_999;
    private const int LastSecondHalfPosition = 90_999;
    private const int FullTime = int.MaxValue;

    private readonly Dictionary<string, (BbcFixture Fixture, int Position, DateTime SeenUtc)> _shown =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fixtures to show for this poll.</summary>
    public List<BbcFixture> Apply(IReadOnlyList<BbcFixture> fixtures, DateTime nowUtc) =>
        fixtures.Select(f => Apply(f, nowUtc)).ToList();

    private BbcFixture Apply(BbcFixture reading, DateTime nowUtc)
    {
        var key = GameMatcher.BuildFixtureKey(reading.Home, reading.Away) + "|" + reading.KickoffUtc.ToString("yyyyMMdd");
        var position = Position(reading);
        if (_shown.TryGetValue(key, out var shown)
            && nowUtc - shown.SeenUtc < HoldLimit
            && IsEarlier(reading, position, shown.Position))
        {
            return shown.Fixture;
        }

        if (position is { } now)
        {
            _shown[key] = (reading, now, nowUtc);
        }
        else
        {
            _shown.Remove(key);
        }

        return reading;
    }

    private static int? Position(BbcFixture f)
    {
        if (f.IsFinished) return FullTime;
        if (f.IsHalfTime) return HalfTime;
        if (f.Minute is not { } minute) return null;

        // The parser packs stoppage time as base * 100 + added (45+2 is 4502).
        return minute >= 1000 ? (minute / 100 * 1000) + (minute % 100) : minute * 1000;
    }

    private static bool IsEarlier(BbcFixture reading, int? position, int shown)
    {
        if (reading.IsFinished)
        {
            return false;
        }

        if (position is null)
        {
            // Not started, or live with no clock: an old copy of the page. A stated status (postponed,
            // abandoned) and a shoot-out are news.
            return reading.PenaltyHomeScore is null
                && reading.PenaltyWinnerGoals is null
                && (reading.HasProgress || string.IsNullOrWhiteSpace(reading.Status));
        }

        // Half time also follows the first half of extra time, so it is only old news during the second half.
        if (reading.IsHalfTime)
        {
            return shown > HalfTime && shown <= LastSecondHalfPosition;
        }

        return position < shown;
    }
}
