using VardyParty.Kernel;

namespace VardyParty.Linux.Services;

/// <summary>
/// The in-app video surface. Embedded playback pins libvlc to <c>vmem</c>, so there is no other
/// window that could show the picture: without the surface nothing is played (Client#252).
/// </summary>
public static class LinuxSurfacePolicy
{
    /// <summary>How long the page may take to hand over the surface. The first one after launch is slow under WSL.</summary>
    public static readonly TimeSpan PresenterWait = TimeSpan.FromSeconds(10);

    public const string NoPictureDetail = "The picture could not be shown. Open the match again.";

    /// <summary>Ends playback without a verdict on the stream: no row is reported, dropped or retried.</summary>
    public static PlaybackResult NoPictureResult() => PlaybackResult.PlayerUnavailable(NoPictureDetail);

    /// <summary>
    /// Whether an attach that waited for the surface may still act: the playback that asked for
    /// it is the current one and still running, and no later attach has replaced it.
    /// </summary>
    public static bool StillWanted(Task? asked, Task? current, long askedAttach, long currentAttach) =>
        asked is { IsCompleted: false } && ReferenceEquals(asked, current) && askedAttach == currentAttach;

    public static async Task<(T? Presenter, string? Failure)> AcquireAsync<T>(Func<Task<T?>>? acquire, TimeSpan wait)
        where T : class
    {
        if (acquire is null)
        {
            return (null, "no frame presenter delegate is wired (page not loaded?)");
        }

        try
        {
            var presenter = await acquire().WaitAsync(wait).ConfigureAwait(false);
            return presenter is null ? (null, "the host did not return a frame presenter") : (presenter, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
