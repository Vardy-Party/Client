#if ANDROID
using System;
using Android.Widget;
using Microsoft.Extensions.Logging;
using VardyParty.Presentation;

namespace VardyParty.Platforms.Android
{
    /// <summary>
    /// Join and leave notices for the native player (Android / Android TV).
    /// What shows, when and for how long is shared
    /// (<see cref="PresenceNoticeFeed"/>); this head only draws a line of text.
    /// Bottom left, silent, never focusable.
    /// </summary>
    public partial class NativeVideoActivity
    {
        private PresenceNoticeBinding? _presenceNoticeBinding;
        private TextView? _presenceNoticeView;

        private void InitializePresenceNotice(FrameLayout root, float density)
        {
            try
            {
                if (VardyParty.AppServiceProvider.ServiceProvider?.GetService(typeof(PresenceNoticeFeed))
                    is not PresenceNoticeFeed feed) return;

                int Dp(float dp) => (int)(dp * density);

                _presenceNoticeView = new TextView(this)
                {
                    Visibility = global::Android.Views.ViewStates.Gone,
                    Focusable = false,
                    Clickable = false,
                };
                _presenceNoticeView.SetTextColor(global::Android.Graphics.Color.ParseColor("#F3F4F6"));
                _presenceNoticeView.SetTextSize(global::Android.Util.ComplexUnitType.Dip, _isTvDevice ? 18 : 14);
                _presenceNoticeView.SetSingleLine(true);
                _presenceNoticeView.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
                var background = new global::Android.Graphics.Drawables.GradientDrawable();
                background.SetColor(global::Android.Graphics.Color.ParseColor("#E6101521"));
                background.SetCornerRadius(Dp(12));
                background.SetStroke(Dp(1), global::Android.Graphics.Color.ParseColor("#33FFFFFF"));
                _presenceNoticeView.Background = background;
                root.AddView(_presenceNoticeView, new FrameLayout.LayoutParams(
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent,
                    global::Android.Views.ViewGroup.LayoutParams.WrapContent)
                {
                    Gravity = global::Android.Views.GravityFlags.Bottom | global::Android.Views.GravityFlags.Left,
                    LeftMargin = Dp(_isTvDevice ? 32 : 16),
                    BottomMargin = Dp(_isTvDevice ? 96 : 72),
                });

                _presenceNoticeBinding = new PresenceNoticeBinding(feed, ShowPresenceNotice, RunOnUiThreadNow);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[NativeVideoActivity] Viewer notices unavailable");
            }
        }

        private void ShowPresenceNotice(string? text)
        {
            try
            {
                if (_presenceNoticeView == null) return;
                if (text != null) _presenceNoticeView.Text = text;
                _presenceNoticeView.Visibility = text == null
                    ? global::Android.Views.ViewStates.Gone
                    : global::Android.Views.ViewStates.Visible;
            }
            catch (Exception ex)
            {
                LogIgnored("PresenceNotice.Show", ex);
            }
        }

        private void PresenceNoticeOnDestroy()
        {
            _presenceNoticeBinding?.Dispose();
            _presenceNoticeBinding = null;
        }
    }
}
#endif
