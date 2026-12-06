namespace VardyParty.Hosting;

/// <summary>
/// Whether the app has any started activity (Android). Fed from the
/// activity lifecycle callbacks for every activity (main page, video player,
/// sign-in), so it covers moving between them, the Home button, a screen-off
/// or app sleep, and another app in front. Raises <paramref name="changed"/>
/// with <c>false</c> once nothing is started any more, and with <c>true</c>
/// when an activity starts again after that. A configuration change
/// (rotation, resize) stops one instance and starts the next, so it is never
/// reported as the background.
/// </summary>
public sealed class AppForegroundTracker(Action<bool> changed)
{
    private readonly object _gate = new();
    private int _started;
    private bool _background;

    public bool IsInForeground
    {
        get
        {
            lock (_gate)
            {
                return !_background;
            }
        }
    }

    public void ActivityStarted()
    {
        bool cameBack;
        lock (_gate)
        {
            _started++;
            cameBack = _background;
            _background = false;
        }

        if (cameBack)
        {
            changed(true);
        }
    }

    public void ActivityStopped(bool isChangingConfigurations)
    {
        bool wentAway;
        lock (_gate)
        {
            _started = Math.Max(0, _started - 1);
            wentAway = _started == 0 && !isChangingConfigurations && !_background;
            if (wentAway)
            {
                _background = true;
            }
        }

        if (wentAway)
        {
            changed(false);
        }
    }
}
