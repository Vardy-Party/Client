namespace VardyParty.Presentation;

/// <summary>
/// The single piece of glue every player host (Windows, Android / Android TV,
/// Linux) uses to run the "VPN reconnecting" toast, so the three heads apply
/// the same steps in the same order and a head cannot drift. A host creates
/// one when its player surface is built and disposes it when the player
/// closes; it supplies only what is genuinely platform-specific: how to show
/// or hide its toast widget, how to cancel its match-event toast, and how to
/// get onto its UI thread.
///
/// Showing: cancel the match-event toast and the stream toast first, then show
/// the reconnect toast. Hiding: hide it, then give the stream toast back if it
/// is still owed. It never touches playback (no switch, no dead-mark, no
/// reload, no seek): the player keeps riding its buffer.
/// </summary>
public sealed class VpnReconnectToastBinding : IDisposable
{
    private readonly VpnReconnectToastPolicy _policy;
    private readonly PlaybackChromePresenter? _chrome;
    private readonly Action<bool> _setToastVisible;
    private readonly Action _cancelMatchToast;
    private readonly Action<Action> _runOnUi;
    private bool _disposed;
    private bool _shown;

    /// <param name="policy">The shared singleton policy.</param>
    /// <param name="chrome">The player's chrome presenter, whose stream toast is blocked while visible.</param>
    /// <param name="setToastVisible">Platform: show or hide the reconnect toast widget (UI thread).</param>
    /// <param name="cancelMatchToast">Platform: drop the showing match-event toast and its queue (UI thread).</param>
    /// <param name="runOnUi">Platform: run an action on the UI thread (inline when already there).</param>
    public VpnReconnectToastBinding(
        VpnReconnectToastPolicy policy,
        PlaybackChromePresenter? chrome,
        Action<bool> setToastVisible,
        Action cancelMatchToast,
        Action<Action> runOnUi)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _chrome = chrome;
        _setToastVisible = setToastVisible ?? throw new ArgumentNullException(nameof(setToastVisible));
        _cancelMatchToast = cancelMatchToast ?? throw new ArgumentNullException(nameof(cancelMatchToast));
        _runOnUi = runOnUi ?? throw new ArgumentNullException(nameof(runOnUi));

        _policy.VisibilityChanged += OnVisibilityChanged;

        // The player may open while the VPN is already reconnecting.
        OnVisibilityChanged();
    }

    /// <summary>The reconnect toast is currently shown by this binding.</summary>
    public bool IsShown => _shown;

    /// <summary>
    /// Stop following the policy. Idempotent. The host removes or hides its own
    /// widget as part of tearing the player down; this makes no host callbacks.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _policy.VisibilityChanged -= OnVisibilityChanged;
        _shown = false;
    }

    private void OnVisibilityChanged() => _runOnUi(Apply);

    private void Apply()
    {
        if (_disposed)
        {
            return;
        }

        // Re-read the policy: two racing updates must settle on the latest.
        if (_policy.IsVisible)
        {
            _cancelMatchToast();
            _chrome?.ApplyToastBlock();
            if (!_shown)
            {
                _shown = true;
                _setToastVisible(true);
            }

            return;
        }

        HideNow();
        _chrome?.ApplyToastBlock();
    }

    private void HideNow()
    {
        if (!_shown)
        {
            return;
        }

        _shown = false;
        _setToastVisible(false);
    }
}
