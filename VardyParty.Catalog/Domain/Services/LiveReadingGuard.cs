using VardyParty.Kernel;

namespace VardyParty.Catalog;

/// <summary>
/// Stops a live match going backwards (Client#296). Each BBC poll can be answered with an older copy of the page,
/// so a reading from an earlier point of the match than one already shown is dropped whole: minute, score and
/// status stay as they were. A score that falls while the clock does not (a disallowed goal) is kept. A source
/// that goes on reporting an earlier point for <see cref="HoldLimit"/> is believed: the later reading was wrong.
/// </summary>
public sealed class LiveReadingGuard
{
    public static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(10);

    // Positions order the points of a match: minute * 1000 plus stoppage, with half time, a shoot-out and full
    // time around them.
    private const int HalfTime = 45_999;
    private const int ExtraTimeInterval = 105_000;
    private const int Shootout = int.MaxValue - 1;
    private const int FullTime = int.MaxValue;

    private readonly Dictionary<string, Shown> _shown = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Shown(BbcFixture Fixture, int Position, DateTime? EarlierSinceUtc = null);

    /// <summary>The fixtures to show for this poll.</summary>
    public List<BbcFixture> Apply(IReadOnlyList<BbcFixture> fixtures, DateTime nowUtc) =>
        fixtures.Select(f => Apply(f, nowUtc)).ToList();

    private BbcFixture Apply(BbcFixture reading, DateTime nowUtc)
    {
        // Keyed by the teams alone: a page read without its kick-off time must still meet what was shown.
        var key = GameMatcher.BuildFixtureKey(reading.Home, reading.Away);
        var position = Position(reading);
        var shown = _shown.GetValueOrDefault(key);
        if (shown is not null && OtherDay(reading, shown.Fixture))
        {
            shown = null;
        }

        if (shown is not null && IsEarlier(reading, position, shown))
        {
            var since = shown.EarlierSinceUtc ?? nowUtc;
            if (nowUtc - since < HoldLimit)
            {
                _shown[key] = shown with { EarlierSinceUtc = since };
                return shown.Fixture;
            }

            shown = null;
        }

        if (position is null && shown is not null && !IsPostponed(reading))
        {
            // News with no clock ("ET"): show it, and go on comparing with the last point that had one.
            _shown[key] = new Shown(reading, shown.Position);
        }
        else if (position is { } point)
        {
            // Half time in extra time does not take the match back to the first interval.
            var keep = reading.IsHalfTime && shown is not null ? Math.Max(shown.Position, point) : point;
            _shown[key] = new Shown(reading, keep);
        }
        else
        {
            _shown.Remove(key);
        }

        return reading;
    }

    private static bool OtherDay(BbcFixture reading, BbcFixture shown) =>
        reading.KickoffUtc != DateTime.MinValue
        && shown.KickoffUtc != DateTime.MinValue
        && reading.KickoffUtc.Date != shown.KickoffUtc.Date;

    private static bool IsPostponed(BbcFixture f) => f.Status.Contains("Postponed", StringComparison.OrdinalIgnoreCase);

    private static bool IsShootout(BbcFixture f) =>
        f.PenaltyHomeScore is not null || f.PenaltyWinnerGoals is not null
        || f.Status.Equals("Penalties", StringComparison.OrdinalIgnoreCase);

    private static int? Position(BbcFixture f)
    {
        if (f.IsFinished) return FullTime;
        if (IsShootout(f)) return Shootout;
        if (f.IsHalfTime) return HalfTime;
        if (f.Minute is not { } minute) return null;

        // The parser packs stoppage time as base * 100 + added (45+2 is 4502).
        return minute >= 1000 ? (minute / 100 * 1000) + (minute % 100) : minute * 1000;
    }

    private static bool IsEarlier(BbcFixture reading, int? position, Shown shown)
    {
        if (reading.IsFinished)
        {
            return false;
        }

        if (position is null)
        {
            // Not started, or live with no clock: an old copy of the page. A stated status ("Postponed", "ET",
            // "AET") is news.
            return string.IsNullOrWhiteSpace(reading.Status) || reading.Status.Equals("Live", StringComparison.OrdinalIgnoreCase);
        }

        // Half time also follows the first half of extra time, so it is old news only between the two.
        if (position == HalfTime)
        {
            return shown.Position > HalfTime && shown.Position < ExtraTimeInterval;
        }

        if (position == Shootout && shown.Position == Shootout)
        {
            // Within a shoot-out the kicks scored only go up.
            return Kicks(reading) < Kicks(shown.Fixture);
        }

        return position < shown.Position;
    }

    private static int Kicks(BbcFixture f) => (f.PenaltyHomeScore ?? 0) + (f.PenaltyAwayScore ?? 0);
}
