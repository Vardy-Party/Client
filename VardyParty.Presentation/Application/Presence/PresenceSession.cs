namespace VardyParty.Presentation;

/// <summary>
/// What the presence socket should be doing: whether to be connected, and which
/// match to report (null is "stop").
/// </summary>
public readonly record struct PresenceTarget(bool Connect, string? Match);

/// <summary>
/// Every presence rule, shared by all platforms
/// (https://github.com/Vardy-Party/Client/issues/378). Hosts report facts
/// (signed in, on screen, player open, picture shown); the socket client
/// follows <see cref="Target"/> and feeds the hub's messages back.
///
/// - A match is watched from its first confirmed picture. Switching streams
///   changes nothing.
/// - A closed player keeps watching for <see cref="CloseDelay"/>, so reopening
///   the same match says nothing.
/// - An app in the background, or minimised, stops after
///   <see cref="AwayDelay"/> even if it is still playing.
/// - With "Share stream health data" off, no match is ever reported. The app
///   still connects and sees others.
///
/// Nothing here can delay or stop playback: it only listens.
/// </summary>
public sealed class PresenceSession : IDisposable
{
    public static readonly TimeSpan CloseDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan AwayDelay = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string?>> Nobody =
        new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);

    private readonly StreamHealthDataCollectionPreference? _sharing;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private IReadOnlyDictionary<string, IReadOnlyList<string?>> _roster = Nobody;
    private ITimer? _closeTimer;
    private ITimer? _awayTimer;
    private PresenceTarget _published;
    private bool _signedIn;
    private bool _foreground = true;
    private bool _away;
    private bool _playerOpen;
    private bool _closeDue;
    private int _closeEpoch;
    private int _awayEpoch;
    private string? _openMatch;
    private string? _watched;

    public PresenceSession(
        StreamHealthDataCollectionPreference? sharing = null,
        PresenceNoticeFeed? notices = null,
        TimeProvider? time = null)
    {
        _sharing = sharing;
        _time = time ?? TimeProvider.System;
        Notices = notices ?? new PresenceNoticeFeed(time: _time);
        if (_sharing is not null)
        {
            _sharing.Changed += OnSharingChanged;
        }
    }

    /// <summary>Raised (possibly off the UI thread) when <see cref="Target"/> changes.</summary>
    public event Action? TargetChanged;

    /// <summary>Raised (possibly off the UI thread) when the watchers change.</summary>
    public event Action? RosterChanged;

    /// <summary>Raised on the socket's thread when the API announces saved changes (Client#455).</summary>
    public event Action<IReadOnlyDictionary<string, long>>? ServerChanged;

    public PresenceNoticeFeed Notices { get; }

    public PresenceTarget Target
    {
        get
        {
            lock (_gate)
            {
                return Compute();
            }
        }
    }

    /// <summary>Everyone else watching that match.</summary>
    public IReadOnlyList<string?> WatchersOf(string? match)
    {
        lock (_gate)
        {
            return match is not null && _roster.TryGetValue(match, out var watchers) ? watchers : [];
        }
    }

    public void SetSignedIn(bool signedIn) => Mutate(() => _signedIn = signedIn);

    /// <summary>False when the app is in the background or its window is minimised.</summary>
    public void SetForeground(bool foreground) => Mutate(() =>
    {
        if (_foreground == foreground)
        {
            return;
        }

        _foreground = foreground;
        _awayEpoch++;
        _awayTimer?.Dispose();
        _awayTimer = null;
        if (!foreground)
        {
            var epoch = _awayEpoch;
            _awayTimer = _time.CreateTimer(_ => OnAway(epoch), null, AwayDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        _away = false;
        // The player closed while we were away: that close is long enough ago.
        if (_closeDue)
        {
            EndWatch();
        }
    });

    public void PlayerShown(string? match)
    {
        Notices.SetPlaying(true);
        Mutate(() =>
        {
            // A player that says "shown" again keeps its match if the pick has been cleared since.
            match ??= _playerOpen ? _openMatch : null;
            _playerOpen = true;
            _openMatch = match;
            CancelClose();
            if (_watched != match)
            {
                _watched = null;
            }
        });
    }

    /// <summary>A stream of the open match has a picture.</summary>
    public void PictureConfirmed() => Mutate(() =>
    {
        if (_playerOpen)
        {
            _watched = _openMatch;
        }
    });

    public void PlayerClosed()
    {
        Notices.SetPlaying(false);
        Mutate(() =>
        {
            if (!_playerOpen)
            {
                return;
            }

            _playerOpen = false;
            _openMatch = null;
            if (_watched is null)
            {
                return;
            }

            CancelClose();
            var epoch = _closeEpoch;
            _closeTimer = _time.CreateTimer(_ => OnClosed(epoch), null, CloseDelay, Timeout.InfiniteTimeSpan);
        });
    }

    public void Receive(PresenceServerMessage? message)
    {
        switch (message)
        {
            case PresenceRosterMessage roster:
                ReplaceRoster(roster.Matches);
                break;
            case PresenceChangedMessage changed:
                ServerChanged?.Invoke(changed.Versions);
                break;
            case PresenceChangeMessage change:
                bool forMe;
                lock (_gate)
                {
                    forMe = _foreground && _playerOpen && change.Match == _openMatch && change.Match == Compute().Match;
                }

                if (forMe)
                {
                    Notices.Post(PresenceWording.Notice(change.Joined, change.Nickname));
                }

                break;
        }
    }

    /// <summary>The socket is gone: nobody can be shown, and no notice is owed.</summary>
    public void Disconnected() => ReplaceRoster(Nobody);

    public void Dispose()
    {
        if (_sharing is not null)
        {
            _sharing.Changed -= OnSharingChanged;
        }

        lock (_gate)
        {
            _closeEpoch++;
            _awayEpoch++;
            _closeTimer?.Dispose();
            _awayTimer?.Dispose();
        }
    }

    private void ReplaceRoster(IReadOnlyDictionary<string, IReadOnlyList<string?>> roster)
    {
        lock (_gate)
        {
            if (_roster.Count == 0 && roster.Count == 0)
            {
                return;
            }

            _roster = roster;
        }

        RosterChanged?.Invoke();
    }

    private void OnSharingChanged() => Mutate(static () => { });

    private void OnClosed(int epoch) => Mutate(() =>
    {
        if (epoch != _closeEpoch)
        {
            return;
        }

        // In the background the longer delay decides.
        if (_foreground)
        {
            EndWatch();
        }
        else
        {
            _closeDue = true;
        }
    });

    private void OnAway(int epoch) => Mutate(() =>
    {
        if (epoch != _awayEpoch)
        {
            return;
        }

        _away = true;
        if (!_playerOpen)
        {
            EndWatch();
        }
    });

    private void CancelClose()
    {
        _closeEpoch++;
        _closeTimer?.Dispose();
        _closeTimer = null;
        _closeDue = false;
    }

    private void EndWatch()
    {
        CancelClose();
        _watched = null;
    }

    private PresenceTarget Compute()
    {
        var connect = _signedIn && !_away;
        return new PresenceTarget(connect, connect && _sharing?.Enabled == true ? _watched : null);
    }

    private void Mutate(Action change)
    {
        bool changed;
        lock (_gate)
        {
            change();
            var target = Compute();
            changed = target != _published;
            _published = target;
        }

        if (changed)
        {
            TargetChanged?.Invoke();
        }
    }
}
