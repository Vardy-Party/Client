using Microsoft.Extensions.Logging;
using VardyParty.Presentation;

namespace VardyParty.Linux.Pages;

/// <summary>
/// Who-is-watching facts and drawing for this head: a minimised window counts
/// as away, and join and leave notices are a line of text bottom left. The
/// rules are shared (<see cref="PresenceSession"/>, <see cref="PresenceNoticeFeed"/>).
/// </summary>
public partial class LinuxHomePage
{
    private PresenceNoticeBinding? _presenceNoticeBinding;
    private Avalonia.Controls.Window? _presenceWindow;

    // The page lives for the process, so these do too.
    private void AttachPresenceNotice(PresenceNoticeFeed feed) =>
        _presenceNoticeBinding ??= new PresenceNoticeBinding(
            feed,
            text =>
            {
                PresenceNoticeLabel.Text = text ?? string.Empty;
                PresenceNotice.IsVisible = text is not null;
            },
            runOnUi: action =>
            {
                if (Dispatcher.IsDispatchRequired)
                    Dispatcher.Dispatch(action);
                else
                    action();
            });

    private void WatchWindowForPresence(Avalonia.Controls.TopLevel top)
    {
        if (_presenceWindow is not null || top is not Avalonia.Controls.Window window)
        {
            return;
        }

        _presenceWindow = window;
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Window.WindowStateProperty)
            {
                return;
            }

            try
            {
                _presence.SetForeground(window.WindowState != Avalonia.Controls.WindowState.Minimized);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[LinuxHome] Window state was not noted for who-is-watching");
            }
        };
    }
}
