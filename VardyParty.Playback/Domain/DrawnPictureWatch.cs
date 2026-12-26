namespace VardyParty.Playback;

/// <summary>
/// Times one look at each attach, a while after its first picture signal (Client#383). Neither the size nor
/// the first frame shows that the viewer saw anything: the player reports both as soon as a frame is sent
/// to the surface. This only records: it never changes what the session does.
/// </summary>
public sealed class DrawnPictureWatch
{
    private long _attach = -1;
    private DateTimeOffset _seenAt;
    private bool _sent;
    private bool _reported;

    /// <summary>Whether a frame of the current attach has been sent to the surface.</summary>
    public bool FrameSent => _sent;

    /// <summary>A picture signal for an attach. True the first time a frame of that attach was sent.</summary>
    public bool Note(long attach, bool frameSent, DateTimeOffset now)
    {
        if (attach != _attach)
        {
            Reset();
            _attach = attach;
            _seenAt = now;
        }

        if (!frameSent || _sent)
        {
            return false;
        }

        _sent = true;
        return true;
    }

    /// <summary>True once per attach, <paramref name="wait"/> after its first picture signal.</summary>
    public bool IsSnapshotDue(long attach, DateTimeOffset now, TimeSpan wait)
    {
        if (attach != _attach || _reported || now - _seenAt < wait)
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
        _sent = false;
        _reported = false;
    }
}
