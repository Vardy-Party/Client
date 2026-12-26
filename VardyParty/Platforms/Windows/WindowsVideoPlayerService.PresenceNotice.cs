#if WINDOWS
using System;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.Presentation;
using WinHorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment;
using WinVerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment;

namespace VardyParty.Platforms.Windows
{
    public partial class WindowsVideoPlayerService
    {
        /// <summary>
        /// Join and leave notices for the Windows player. What shows, when and
        /// for how long is shared (<see cref="PresenceNoticeFeed"/>); this head
        /// only draws a line of text. Bottom left, silent.
        /// </summary>
        private sealed partial class PlayerSession
        {
            private PresenceNoticeBinding? presenceNoticeBinding;
            private Microsoft.UI.Xaml.Controls.Border? presenceNoticeBorder;
            private Microsoft.UI.Xaml.Controls.TextBlock? presenceNoticeText;

            private void InitializePresenceNoticeOverlay()
            {
                try
                {
                    var feed = _host._services.GetService<PresenceNoticeFeed>();
                    if (feed == null || playerGrid == null || presenceNoticeBinding != null) return;

                    presenceNoticeText ??= new Microsoft.UI.Xaml.Controls.TextBlock
                    {
                        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            global::Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6)),
                        FontSize = 15,
                        IsHitTestVisible = false,
                    };
                    presenceNoticeBorder ??= new Microsoft.UI.Xaml.Controls.Border
                    {
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            global::Windows.UI.Color.FromArgb(0xE6, 0x10, 0x15, 0x21)),
                        BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            global::Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                        BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                        CornerRadius = new Microsoft.UI.Xaml.CornerRadius(12),
                        Padding = new Microsoft.UI.Xaml.Thickness(14, 10, 14, 10),
                        HorizontalAlignment = WinHorizontalAlignment.Left,
                        VerticalAlignment = WinVerticalAlignment.Bottom,
                        Margin = new Microsoft.UI.Xaml.Thickness(32, 0, 0, 96),
                        Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
                        IsHitTestVisible = false,
                        Child = presenceNoticeText,
                    };

                    if (!playerGrid.Children.Contains(presenceNoticeBorder))
                    {
                        playerGrid.Children.Add(presenceNoticeBorder);
                        Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(presenceNoticeBorder, 125);
                    }

                    presenceNoticeBinding = new PresenceNoticeBinding(
                        feed,
                        ShowPresenceNotice,
                        runOnUi: action =>
                        {
                            if (MainThread.IsMainThread)
                                action();
                            else
                                MainThread.BeginInvokeOnMainThread(action);
                        });
                }
                catch (Exception ex)
                {
                    _host.LogIgnored("InitializePresenceNoticeOverlay", ex);
                }
            }

            private void ShowPresenceNotice(string? text)
            {
                try
                {
                    if (presenceNoticeBorder == null || presenceNoticeText == null) return;
                    if (text != null) presenceNoticeText.Text = text;
                    presenceNoticeBorder.Visibility = text == null
                        ? Microsoft.UI.Xaml.Visibility.Collapsed
                        : Microsoft.UI.Xaml.Visibility.Visible;
                }
                catch (Exception ex)
                {
                    _host.LogIgnored("ShowPresenceNotice", ex);
                }
            }

            private void TeardownPresenceNoticeOverlay()
            {
                ShowPresenceNotice(null);
                presenceNoticeBinding?.Dispose();
                presenceNoticeBinding = null;
            }
        }
    }
}
#endif
