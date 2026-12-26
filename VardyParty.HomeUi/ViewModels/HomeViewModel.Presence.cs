using Microsoft.Extensions.Logging;
using VardyParty.Kernel;
using VardyParty.Ports;
using VardyParty.Presentation;

namespace VardyParty.HomeUi;

/// <summary>
/// Nicknames and who is watching (Client#378): the menu's nickname box and the
/// watchers line on the cards. Both are event driven; nothing ticks here.
/// </summary>
public sealed partial class HomeViewModel
{
    public const string NicknameTakenText = "That nickname is taken. Try another.";
    public const string NicknameInvalidText = "A nickname is 2 to 10 letters, numbers or emoji.";
    public const string NicknameFailedText = "Couldn't save the nickname. Try again.";
    public const string NicknameSavedText = "Nickname saved.";
    public const string NicknameRemovedText = "Nickname removed.";

    private readonly PresenceSession? _presence;
    private readonly INicknameService? _nicknames;
    private bool _pendingRoster;
    private string _nicknameText = string.Empty;
    private string _savedNickname = string.Empty;
    private string _nicknameStatus = string.Empty;
    private bool _nicknameBusy;
    private int _nicknameEpoch;

    public bool ShowNickname => CanSignOut && _nicknames is not null;

    /// <summary>The text in the menu's box.</summary>
    public string NicknameText
    {
        get => _nicknameText;
        set
        {
            value ??= string.Empty;
            if (_nicknameText == value) return;
            _nicknameText = value;
            Raise(nameof(NicknameText));
        }
    }

    public string NicknameStatus
    {
        get => _nicknameStatus;
        private set
        {
            if (_nicknameStatus == value) return;
            _nicknameStatus = value;
            Raise(nameof(NicknameStatus));
            Raise(nameof(HasNicknameStatus));
        }
    }

    public bool HasNicknameStatus => _nicknameStatus.Length > 0;

    /// <summary>
    /// Stores what is in the box; a blank box releases the nickname, but only one the viewer has
    /// been shown: the box is also blank before the stored name has been read.
    /// </summary>
    public async Task SaveNicknameAsync()
    {
        if (_nicknames is null || !CanSignOut || _nicknameBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(NicknameText) && _savedNickname.Length == 0)
        {
            return;
        }

        _nicknameBusy = true;
        var epoch = ++_nicknameEpoch;
        NicknameStatus = string.Empty;
        try
        {
            var result = await _nicknames.SetAsync(NicknameText).ConfigureAwait(true);
            if (epoch != _nicknameEpoch) return;

            switch (result.Outcome)
            {
                case NicknameOutcome.Ok:
                    // The API tidies spacing, so show what it stored.
                    _savedNickname = result.Nickname ?? string.Empty;
                    NicknameText = _savedNickname;
                    NicknameStatus = _savedNickname.Length > 0 ? NicknameSavedText : NicknameRemovedText;
                    break;
                case NicknameOutcome.Taken:
                    NicknameStatus = NicknameTakenText;
                    break;
                case NicknameOutcome.Invalid:
                    NicknameStatus = string.IsNullOrWhiteSpace(result.Error) ? NicknameInvalidText : result.Error;
                    break;
                default:
                    NicknameStatus = NicknameFailedText;
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Saving the nickname failed");
            NicknameStatus = NicknameFailedText;
        }
        finally
        {
            _nicknameBusy = false;
        }
    }

    /// <summary>Read once each time the menu opens: another device may have changed it.</summary>
    private async void RefreshNickname()
    {
        if (_nicknames is null || !CanSignOut || _nicknameBusy)
        {
            return;
        }

        var epoch = ++_nicknameEpoch;
        NicknameStatus = string.Empty;
        try
        {
            var result = await _nicknames.GetAsync().ConfigureAwait(true);
            if (epoch != _nicknameEpoch || result.Outcome != NicknameOutcome.Ok) return;

            // Leave a half-typed name alone.
            var untouched = NicknameText == _savedNickname;
            _savedNickname = result.Nickname ?? string.Empty;
            if (untouched)
            {
                NicknameText = _savedNickname;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Reading the nickname failed");
        }
    }

    private void StartPresence(IPresenceRuntime? runtime)
    {
        if (_presence is not null)
        {
            _presence.RosterChanged += OnRosterChanged;
        }

        try
        {
            runtime?.Start();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Who-is-watching could not start");
        }
    }

    private void StopPresence()
    {
        if (_presence is not null)
        {
            _presence.RosterChanged -= OnRosterChanged;
        }
    }

    private void OnSignedInChanged(bool signedIn)
    {
        if (!signedIn)
        {
            // Another account may sign in: forget this one's text.
            _nicknameEpoch++;
            _savedNickname = string.Empty;
            NicknameText = string.Empty;
            NicknameStatus = string.Empty;
        }

        Raise(nameof(ShowNickname));
        _presence?.SetSignedIn(signedIn);
    }

    private void OnRosterChanged()
    {
        lock (_pendingLock)
        {
            _pendingRoster = true;
        }

        NotifyWorkQueued();
    }

    private void ApplyWatchers()
    {
        foreach (var card in EnumerateCards())
        {
            card.Watchers = WatchersOf(card.Game);
        }
    }

    private WatchersLine WatchersOf(Game game) =>
        _presence is null
            ? WatchersLine.None
            : PresenceWording.Watchers(_presence.WatchersOf(PresenceMatchKey.For(game)));
}
