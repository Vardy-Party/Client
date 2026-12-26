namespace VardyParty.Playback;

/// <summary>
/// Tells apart "the decoder knows the picture size" from "a frame was drawn". The session counts either
/// as a picture, so a screen that stays black after a size leaves no trace (Client#383). This only
/// records and reports: it never changes what the session does.
/// </summary>
public sealed class DrawnPictureWatch
{
    private long _attach = -1;
    private DateTimeOffset _seenAt;
    private bool _drawn;
    private bool _reported;

    /// <summary>A picture signal for an attach. True the first time a frame of that attach was drawn.</summary>
    public bool Note(long attach, bool frameDrawn, DateTimeOffset now)
    {
        if (attach != _attach)
        {
            Reset();
            _attach = attach;
            _seenAt = now;
        }

        if (!frameDrawn || _drawn)
        {
            return false;
        }

        _drawn = true;
        return true;
    }

    /// <summary>True once: a size was seen at least <paramref name="wait"/> ago and no frame has been drawn.</summary>
    public bool IsOverdue(long attach, DateTimeOffset now, TimeSpan wait)
    {
        if (attach != _attach || _drawn || _reported || now - _seenAt < wait)
        {
            return false;
        }

        _reported = true;
        return true;
    }

    /// <summary>The same attach is being prepared again.</summary>
    public void Reset()
    {
        _attach = -1;
        _drawn = false;
        _reported = false;
    }
}
