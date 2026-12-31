using VardyParty.Kernel;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

/// <summary>The one status line for the CDN rechecks that run side by side.</summary>
internal static class CdnRecheckStatus
{
    /// <summary>
    /// The <paramref name="rows"/> waiting in all, and the nearest of <paramref name="nextChecks"/> (null for a
    /// recheck that is not waiting). Null when none is waiting. A row listed twice counts once: during a
    /// round it is in flight and, once it has its verdict, can already be queued again.
    /// </summary>
    public static string? Line(IEnumerable<StreamModel> rows, DateTime now, params DateTime?[] nextChecks)
    {
        if (nextChecks.Min() is not { } soonest)
            return null;
        var wait = soonest > now ? soonest - now : TimeSpan.Zero;
        var next = wait < TimeSpan.FromMinutes(1) ? $"{wait.TotalSeconds:F0}s" : $"{wait.TotalMinutes:F0} min";
        var count = rows.Distinct(ReferenceEqualityComparer.Instance).Count();
        return $"{CdnReachabilityPolicy.RecheckingMessage}: {count} stream(s), next check in {next}";
    }
}
