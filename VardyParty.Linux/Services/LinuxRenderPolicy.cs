namespace VardyParty.Linux.Services;

/// <summary>
/// Host-dependent motion choice for the Linux head, kept pure (env reader
/// injected) so it unit-tests without a display.
///
/// Field evidence (WSLg, 3.8.2+301): with the homepage idle, the process sat
/// at ~160-225% CPU (UI thread, render thread, GC) and looked frozen. Avalonia
/// rasterises in software there (llvmpipe is blacklisted for GLX), and the
/// infinite live-dot pulses plus the crest's ambient shimmer invalidate the
/// tree every frame, so the render queue never drains. A/B on the same host:
/// motion on 160-165% CPU, reduced motion 6-7%. Forcing X11 software
/// rendering made no difference. So WSL defaults to reduced motion.
/// </summary>
public static class LinuxRenderPolicy
{
    /// <summary><c>VARDYPARTY_LINUX_REDUCE_MOTION=0|1</c>: force idle animations on/off.</summary>
    public const string ReduceMotionEnv = "VARDYPARTY_LINUX_REDUCE_MOTION";

    /// <summary>
    /// True when recurring decorative animations must not start. An explicit
    /// env value wins; otherwise WSL (software-raster test host) reduces
    /// motion and native Linux keeps it.
    /// </summary>
    public static bool ReduceMotion(bool isWsl, Func<string, string?> getEnv) =>
        ParseFlag(getEnv(ReduceMotionEnv)) ?? isWsl;

    internal static bool? ParseFlag(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" => true,
        "0" or "false" => false,
        _ => null,
    };
}
