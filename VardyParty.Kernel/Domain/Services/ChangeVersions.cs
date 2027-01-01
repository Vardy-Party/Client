using System.Collections.Concurrent;
using System.Globalization;

namespace VardyParty.Kernel;

/// <summary>
/// The newest change version of each route's answers that the app has used this run (Client#455, API#139): the
/// <c>X-Change-Version</c> header of <c>GET /new</c> and <c>GET /api/vpn/best-server</c>. A route's
/// kinds are its own, so one table serves both. Versions only rise within a kind and are never
/// compared across kinds.
/// </summary>
public sealed class ChangeVersions(TimeProvider? time = null)
{
    public const string HeaderName = "X-Change-Version";

    public const string TeamAliases = "teamAliases";
    public const string LeagueAliases = "leagueAliases";
    public const string IgnoredLeagues = "ignoredLeagues";
    public const string VpnBestServer = "vpnBestServer";

    /// <summary>The kinds that mean the games are to be fetched again.</summary>
    public static readonly IReadOnlyList<string> CatalogKinds = [TeamAliases, LeagueAliases, IgnoredLeagues];

    /// <summary>
    /// How long to wait before asking a route again while it reports an older version than the one
    /// announced, or none. After the last, the route's timed refresh is left to it.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    private readonly ConcurrentDictionary<string, (long Version, long FirstSeen)> _reported = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// The header's versions by kind. Empty without one (nothing saved yet, or the API could not
    /// read its versions).
    /// </summary>
    public static IReadOnlyDictionary<string, long> Read(HttpResponseMessage response)
    {
        var read = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!response.Headers.TryGetValues(HeaderName, out var values))
        {
            return read;
        }

        foreach (var entry in values.SelectMany(value => value.Split(',')))
        {
            var pair = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length == 2
                && pair[0].Length > 0
                && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                read[pair[0]] = version;
            }
        }

        return read;
    }

    /// <summary>Records the versions of an answer the app has used.</summary>
    public void Report(IReadOnlyDictionary<string, long> seen)
    {
        var now = _time.GetTimestamp();
        foreach (var (kind, version) in seen)
        {
            _reported.AddOrUpdate(
                kind, (version, now), (_, known) => version > known.Version ? (version, now) : known);
        }
    }

    /// <summary>0 while the kind has never been reported.</summary>
    public long Reported(string kind) => _reported.GetValueOrDefault(kind).Version;

    /// <summary>
    /// <paramref name="version"/> is below the newest one reported (none counts as 0), and that one was
    /// first reported less than <paramref name="window"/> ago (Client#466).
    /// </summary>
    public bool IsOlderThanRecent(string kind, long version, TimeSpan window) =>
        _reported.TryGetValue(kind, out var newest)
        && version < newest.Version
        && _time.GetElapsedTime(newest.FirstSeen) < window;
}
