using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VardyParty.HomeUi.Views;
using VardyParty.Ports;
using Button = Avalonia.Controls.Button;
using Dispatcher = Avalonia.Threading.Dispatcher;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Thickness = Avalonia.Thickness;
using Window = Avalonia.Controls.Window;

namespace VardyParty.Linux.Services;

/// <summary>
/// Linux has no MAUI file picker, so Choose WireGuard profile opens a dialog that takes the
/// profile either from a file (Avalonia storage provider, when the desktop offers one) or
/// pasted as text. The text sits only in the dialog's box: it is not bound, not logged and
/// has no undo history, and the box is emptied when the dialog closes (best effort: .NET
/// strings are immutable, so copies can linger until collected). An invalid paste is
/// explained inside the dialog and kept, so it is not lost.
/// </summary>
public sealed class LinuxVpnProfileInput : IVpnProfileInput
{
    public const string NoWindow = "The window is not ready to show the profile dialog.";
    public const string NoChooser = "This desktop has no file chooser. Paste the profile text instead.";

    private readonly IVpnProfileValidator? _validator;

    public LinuxVpnProfileInput(IVpnProfileValidator? validator = null)
    {
        _validator = validator;
    }

    public async Task<VpnProfileInputResult> RequestAsync(CancellationToken cancellationToken = default)
    {
        var entered = await Dispatcher.UIThread.InvokeAsync(() => ShowAsync(cancellationToken));
        return entered.NoWindow
            ? VpnProfileInputResult.Failure(NoWindow)
            : VpnProfileInputResult.FromEntered(entered.Text);
    }

    private async Task<(string? Text, bool NoWindow)> ShowAsync(CancellationToken cancellationToken)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null)
        {
            return (null, true);
        }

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
                ? LinuxVpnProfileDialogPolicy.DecideFromShortcut(text, _validator)
                : LinuxVpnProfileDialogPolicy.Decide(text, _validator);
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

        chooseFile.Click += async (_, _) =>
        {
            chooseFile.IsEnabled = false;
            try
            {
                var provider = dialog.StorageProvider;
                if (!provider.CanOpen)
                {
                    note.Text = NoChooser;
                    return;
                }

                var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "WireGuard configuration",
                    AllowMultiple = false,
                });
                if (files.Count == 0)
                {
                    return;
                }

                await using var stream = await files[0].OpenReadAsync();
                var read = await MauiVpnProfileInput.ReadAsync(stream);
                if (read.Kind == VpnProfileInputKind.Text)
                {
                    box.Text = read.Conf;
                    note.Text = "";
                }
                else
                {
                    note.Text = read.Error ?? MauiVpnProfileInput.NotAProfile;
                }
            }
            catch (Exception ex)
            {
                note.Text = "The file chooser failed (" + ex.GetType().Name + "). Paste the profile text instead.";
            }
            finally
            {
                chooseFile.IsEnabled = true;
            }
        };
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

        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
        try
        {
            return (await dialog.ShowDialog<string?>(owner), false);
        }
        finally
        {
            box.Text = "";
        }
    }
}
