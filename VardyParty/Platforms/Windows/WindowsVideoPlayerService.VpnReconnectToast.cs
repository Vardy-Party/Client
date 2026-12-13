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
        /// "VPN reconnecting" toast for the Windows player session. Policy and
        /// the show / cancel / restore sequence are shared
        /// (<see cref="VpnReconnectToastPolicy"/>, <see cref="VpnReconnectToastBinding"/>);
        /// this head only renders a Border, cancels its own match-event toast
        /// and gets onto the UI thread. It never touches playback: no switch,
        /// no dead-mark, no reload, no seek.
        /// </summary>
        private sealed partial class PlayerSession
        {
            private VpnReconnectToastPolicy? vpnToastPolicy;
            private VpnReconnectToastBinding? vpnToastBinding;
            private Microsoft.UI.Xaml.Controls.Border? vpnToastBorder;

            /// <summary>True while the reconnecting toast owns the screen.</summary>
            private bool VpnToastBlocksOtherToasts => vpnToastPolicy?.BlocksOtherToasts == true;

            private VpnReconnectToastPolicy? ResolveVpnToastPolicy() =>
                vpnToastPolicy ??= _host._services.GetService<VpnReconnectToastPolicy>();

            private void InitializeVpnReconnectToastOverlay()
            {
                try
                {
                    var policy = ResolveVpnToastPolicy();
                    if (policy == null || playerGrid == null || vpnToastBinding != null) return;

                    vpnToastBorder ??= CreateVpnToastBorder();
                    if (!playerGrid.Children.Contains(vpnToastBorder))
                    {
                        playerGrid.Children.Add(vpnToastBorder);
                        Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(vpnToastBorder, 130);
                    }

                    vpnToastBinding = new VpnReconnectToastBinding(
                        policy,
                        chrome,
                        setToastVisible: SetVpnToastVisible,
                        cancelMatchToast: CancelMatchToastForVpnToast,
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
                    _host.LogIgnored("InitializeVpnReconnectToastOverlay", ex);
                }
            }

            private void TeardownVpnReconnectToastOverlay()
            {
                try
                {
                    vpnToastBinding?.Dispose();
                    vpnToastBinding = null;
                    if (vpnToastBorder != null)
                    {
                        vpnToastBorder.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    }
                }
                catch (Exception ex)
                {
                    _host.LogIgnored("TeardownVpnReconnectToastOverlay", ex);
                }
            }

            private static Microsoft.UI.Xaml.Controls.Border CreateVpnToastBorder() => new()
            {
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    global::Windows.UI.Color.FromArgb(0xE6, 0x10, 0x15, 0x21)),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    global::Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
                CornerRadius = new Microsoft.UI.Xaml.CornerRadius(12),
                Padding = new Microsoft.UI.Xaml.Thickness(14, 10, 14, 10),
                HorizontalAlignment = WinHorizontalAlignment.Center,
                VerticalAlignment = WinVerticalAlignment.Top,
                Margin = new Microsoft.UI.Xaml.Thickness(0, 24, 0, 0),
                Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = new Microsoft.UI.Xaml.Controls.TextBlock
                {
                    Text = VpnReconnectToastPolicy.Text,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        global::Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6)),
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    IsHitTestVisible = false,
                },
            };

            private void SetVpnToastVisible(bool visible)
            {
                if (vpnToastBorder == null) return;
                vpnToastBorder.Visibility = visible
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;
            }

            /// <summary>Drop the showing match-event toast and its queue (dropped, not delayed).</summary>
            private void CancelMatchToastForVpnToast()
            {
                matchToastQueue.Clear();
                matchToastShowing = false;
                matchToastEpoch++;
                matchToastHideTimer?.Stop();
                if (matchToastBorder != null)
                {
                    matchToastBorder.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                }
            }
        }
    }
}
#endif
