#if ANDROID
using System;
using Android.Widget;
using Microsoft.Extensions.Logging;
using VardyParty.Presentation;

namespace VardyParty.Platforms.Android
{
    /// <summary>
    /// "VPN reconnecting" toast for the native player (Android / Android TV).
    /// Policy and the show / cancel / restore sequence are shared
    /// (<see cref="VpnReconnectToastPolicy"/>, <see cref="VpnReconnectToastBinding"/>);
    /// this head only renders a view, cancels its own match-event and system
    /// toasts, and gets onto the UI thread. It never touches playback: no
    /// switch, no dead-mark, no reload, no seek.
    /// </summary>
    public partial class NativeVideoActivity
    {
        private VpnReconnectToastPolicy? _vpnToastPolicy;
        private bool _vpnToastPolicyResolved;
        private VpnReconnectToastBinding? _vpnToastBinding;
        private TextView? _vpnToastView;
        private Toast? _systemToast;

        /// <summary>The shared singleton, or null before the app container exists.</summary>
        private VpnReconnectToastPolicy? VpnToastPolicy
        {
            get
            {
                if (!_vpnToastPolicyResolved)
                {
                    _vpnToastPolicy = VardyParty.AppServiceProvider.ServiceProvider?
                        .GetService(typeof(VpnReconnectToastPolicy)) as VpnReconnectToastPolicy;
                    _vpnToastPolicyResolved = _vpnToastPolicy != null;
                }

                return _vpnToastPolicy;
            }
        }

        private void InitializeVpnReconnectToast(FrameLayout root, float density)
        {
            try
            {
                var policy = VpnToastPolicy;
                if (policy == null) return;

                int Dp(float dp) => (int)(dp * density);

                _vpnToastView = new TextView(this)
                {
                    Text = VpnReconnectToastPolicy.Text,
                    Visibility = global::Android.Views.ViewStates.Gone,
                    Focusable = false,
                    Clickable = false,
                };
                _vpnToastView.SetTextColor(global::Android.Graphics.Color.ParseColor("#F3F4F6"));
                _vpnToastView.SetTextSize(global::Android.Util.ComplexUnitType.Dip, _isTvDevice ? 18 : 14);
                _vpnToastView.SetTypeface(_vpnToastView.Typeface, global::Android.Graphics.TypefaceStyle.Bold);
                _vpnToastView.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
                var background = new global::Android.Graphics.Drawables.GradientDrawable();
                background.SetColor(global::Android.Graphics.Color.ParseColor("#E6101521"));
                background.SetCornerRadius(Dp(12));
                background.SetStroke(Dp(1), global::Android.Graphics.Color.ParseColor("#33FFFFFF"));
                _vpnToastView.Background = background;
                root.AddView(_vpnToastView, new FrameLayout.LayoutParams(
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent)
                {
                    Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.CenterHorizontal,
                    TopMargin = Dp(_isTvDevice ? 32 : 16),
                });

                _vpnToastBinding = new VpnReconnectToastBinding(
                    policy,
                    EnsureChrome(),
                    setToastVisible: SetVpnToastVisible,
                    cancelMatchToast: CancelMatchToastForVpnToast,
                    runOnUi: RunOnUiThreadNow);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] VPN reconnecting toast unavailable");
            }
        }

        private void RunOnUiThreadNow(Action action)
        {
            if (global::Android.OS.Looper.MyLooper() == global::Android.OS.Looper.MainLooper)
                action();
            else
                RunOnUiThread(action);
        }

        private void SetVpnToastVisible(bool visible)
        {
            if (_vpnToastView == null) return;
            _vpnToastView.Visibility = visible
                ? global::Android.Views.ViewStates.Visible
                : global::Android.Views.ViewStates.Gone;

            if (visible)
            {
                // A system toast already on screen goes with the rest.
                try { _systemToast?.Cancel(); } catch (Exception ex) { LogIgnored("Toast.CancelForVpn", ex); }
                _systemToast = null;
                return;
            }

            // Back to Connected: give the stream toast back if it is still owed.
            try { ShowStreamToastIfNeeded(); } catch (Exception ex) { LogIgnored("StreamToast.RestoreAfterVpn", ex); }
        }

        /// <summary>Drop the showing match-event toast and its queue (dropped, not delayed).</summary>
        private void CancelMatchToastForVpnToast()
        {
            _matchToastQueue.Clear();
            _matchToastShowing = false;
            _matchToastEpoch++;
            if (_matchToastHandler != null && _matchToastHideRunnable != null)
            {
                _matchToastHandler.RemoveCallbacks(_matchToastHideRunnable);
            }

            if (_matchToastView != null)
            {
                _matchToastView.Animate()?.Cancel();
                _matchToastView.Visibility = global::Android.Views.ViewStates.Gone;
            }
        }

        /// <summary>Show a system toast unless the reconnecting toast is up, and remember it to cancel.</summary>
        private void ShowSystemToast(string message)
        {
            if (VpnToastPolicy?.BlocksOtherToasts == true) return;
            _systemToast = Toast.MakeText(this, message, ToastLength.Short);
            _systemToast?.Show();
        }

        private void VpnReconnectToastOnDestroy()
        {
            try
            {
                _vpnToastBinding?.Dispose();
                _vpnToastBinding = null;
                _systemToast?.Cancel();
                _systemToast = null;
            }
            catch
            {
                // Toast teardown must never break player teardown.
            }
        }
    }
}
#endif
