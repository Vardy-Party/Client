namespace VardyParty.Presentation;

/// <summary>
/// Join and leave notices over the picture, one at a time. Silent, and separate
/// from goal notifications (their own place, not affected by that switch).
/// Only while a stream is on screen; they wait while the "VPN reconnecting"
/// toast is up. Timers exist only while a notice is showing.
/// </summary>
public sealed class PresenceNoticeFeed : IDisposable
{
    public static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(4);

    /// <summary>Waiting notices kept; the oldest go first.</summary>
    public const int Waiting = 5;

    private readonly VpnReconnectToastPolicy? _block;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly LinkedList<string> _queue = new();
    private ITimer? _timer;
    private string? _current;
    private int _epoch;
    private bool _playing;

    public PresenceNoticeFeed(VpnReconnectToastPolicy? block = null, TimeProvider? time = null)
    {
        _block = block;
        _time = time ?? TimeProvider.System;
        if (_block is not null)
        {
            _block.VisibilityChanged += OnBlockChanged;
        }
    }

    /// <summary>Raised (possibly off the UI thread) when <see cref="Current"/> changes.</summary>
    public event Action? Changed;

    /// <summary>The notice to draw, or null for none.</summary>
    public string? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public void SetPlaying(bool playing) => Mutate(() =>
    {
        _playing = playing;
        if (!playing)
        {
            _queue.Clear();
            Hide();
        }
    });

    public void Post(string text) => Mutate(() =>
    {
        if (!_playing)
        {
            return;
        }

        _queue.AddLast(text);
        while (_queue.Count > Waiting)
        {
            _queue.RemoveFirst();
        }
    });

    public void Clear() => Mutate(() =>
    {
        _queue.Clear();
        Hide();
    });

    public void Dispose()
    {
        if (_block is not null)
        {
            _block.VisibilityChanged -= OnBlockChanged;
        }

        lock (_gate)
        {
            _queue.Clear();
            Hide();
        }
    }

    private void OnBlockChanged() => Mutate(() =>
    {
        // Covered up before it was read: show it again afterwards.
        if (_block!.BlocksOtherToasts && _current is { } covered)
        {
            _queue.AddFirst(covered);
            Hide();
        }
    });

    private void Mutate(Action change)
    {
        bool changed;
        lock (_gate)
        {
            var before = _current;
            change();
            ShowNext();
            changed = !string.Equals(before, _current, StringComparison.Ordinal);
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    private void ShowNext()
    {
        if (_current is not null || !_playing || _queue.First is not { } next
            || _block?.BlocksOtherToasts == true)
        {
            return;
        }

        _queue.RemoveFirst();
        _current = next.Value;
        var epoch = ++_epoch;
        _timer = _time.CreateTimer(_ => Expire(epoch), null, ShowFor, Timeout.InfiniteTimeSpan);
    }

    private void Expire(int epoch)
    {
        // Two notices with the same words are still two changes to the screen.
        lock (_gate)
        {
            if (epoch != _epoch)
            {
                return;
            }

            Hide();
        }

        Changed?.Invoke();
        Mutate(static () => { });
    }

    private void Hide()
    {
        _epoch++;
        _timer?.Dispose();
        _timer = null;
        _current = null;
    }
}
