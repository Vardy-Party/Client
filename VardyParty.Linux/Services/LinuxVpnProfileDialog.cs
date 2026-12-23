using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using VardyParty.Ports;
using Button = Avalonia.Controls.Button;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Thickness = Avalonia.Thickness;
using Window = Avalonia.Controls.Window;

namespace VardyParty.Linux.Services;

/// <summary>The dialog and the controls the caller drives.</summary>
internal sealed record LinuxVpnProfileDialogParts(Window Dialog, TextBox Box, TextBlock Note, Button ChooseFile, Button Use);

/// <summary>
/// The WireGuard profile dialog's window and its keys and buttons. Avalonia only, so headless tests
/// raise real key events on it (Client#277). It closes with the text, or null when cancelled.
/// </summary>
internal static class LinuxVpnProfileDialog
{
    public static LinuxVpnProfileDialogParts Create(IVpnProfileValidator? validator)
    {
        var note = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 20 };
        var box = new TextBox
        {
            AcceptsReturn = true,
            IsUndoEnabled = false,
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            Height = 260,
            PlaceholderText = "Paste the WireGuard file here ([Interface] and [Peer]), or choose a file or QR image.",
        };
        var chooseFile = new Button { Content = "Choose file…" };
        var use = new Button { Content = "Use profile" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "WireGuard profile",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = LinuxVpnProfileDialogPolicy.Hint, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    box,
                    note,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { chooseFile, cancel, use },
                    },
                },
            },
        };

        var submitted = false;

        void Accept(bool fromShortcut)
        {
            // Key auto-repeat can deliver Ctrl+Enter many times before the dialog is gone.
            if (submitted)
            {
                return;
            }

            var text = box.Text ?? "";
            var decision = fromShortcut
                ? LinuxVpnProfileDialogPolicy.DecideFromShortcut(text, validator)
                : LinuxVpnProfileDialogPolicy.Decide(text, validator);
            if (!decision.Accept)
            {
                if (decision.Note.Length > 0)
                {
                    note.Text = decision.Note;
                }

                return;
            }

            submitted = true;
            dialog.Close(text);
        }

        use.Click += (_, _) => Accept(fromShortcut: false);
        cancel.Click += (_, _) => dialog.Close(null);
        // Tunnel, not bubble: the multi-line box handles Enter itself (a new line) and marks it handled, so a
        // plain KeyDown handler on the window never saw Ctrl+Enter (Client#253).
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            var modifiers = e.KeyModifiers;
            if (LinuxVpnProfileDialogPolicy.IsSubmitKey(
                    e.Key == Key.Enter,
                    modifiers.HasFlag(KeyModifiers.Control),
                    modifiers.HasFlag(KeyModifiers.Shift),
                    modifiers.HasFlag(KeyModifiers.Alt),
                    modifiers.HasFlag(KeyModifiers.Meta)))
            {
                e.Handled = true;
                Accept(fromShortcut: true);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        dialog.Opened += (_, _) => box.Focus();

        return new LinuxVpnProfileDialogParts(dialog, box, note, chooseFile, use);
    }
}
