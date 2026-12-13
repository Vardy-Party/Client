namespace VardyParty.Hosting;

/// <summary>
/// The "tell subscribers" half of <see cref="VpnCoordinator"/>: the <see cref="Changed"/>
/// event, the count of changes announced, and the last published state key used to
/// suppress repeats. It performs no I/O and holds no VPN rules: the coordinator still
/// derives <see cref="IVpnCoordinator.ConnectionState"/> from its own facts, computes the
/// key, and does the logging and exit-stage reporting around each publish.
/// </summary>
internal sealed class VpnStatusPublisher
{
    private int _publishedKey;
    private long _changeCount;

    /// <param name="initialKey">The key subscribers are treated as already having been told.</param>
    public VpnStatusPublisher(int initialKey)
    {
        _publishedKey = initialKey;
    }

    /// <summary>Raised whenever the coordinator's state or status moved.</summary>
    public event Action? Changed;

    /// <summary>How many changes have been announced; compare before/after to detect one.</summary>
    public long ChangeCount => Interlocked.Read(ref _changeCount);

    /// <summary>Raises <see cref="Changed"/> without recording a change.</summary>
    public void Raise() => Changed?.Invoke();

    /// <summary>Records a change and raises <see cref="Changed"/>.</summary>
    public void Announce()
    {
        Interlocked.Increment(ref _changeCount);
        Raise();
    }

    /// <summary>
    /// Stores <paramref name="key"/> as the last published state. Returns true (and counts a
    /// change) when it differs from the previous one or <paramref name="force"/> is set; the
    /// caller then does its side effects and calls <see cref="Raise"/>.
    /// </summary>
    public bool TryMove(int key, bool force = false)
    {
        if (Interlocked.Exchange(ref _publishedKey, key) == key && !force)
        {
            return false;
        }

        Interlocked.Increment(ref _changeCount);
        return true;
    }

    /// <summary>
    /// Stores <paramref name="key"/> and counts a change unconditionally (a status line was
    /// written); the caller then does its side effects and calls <see cref="Raise"/>.
    /// </summary>
    public void Record(int key)
    {
        Interlocked.Exchange(ref _publishedKey, key);
        Interlocked.Increment(ref _changeCount);
    }
}
