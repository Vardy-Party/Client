using Avalonia;
using Button = Avalonia.Controls.Button;
using Dispatcher = Avalonia.Threading.Dispatcher;
using HorizontalAlignment = Avalonia.Layout.HorizontalAlignment;
using Thickness = Avalonia.Thickness;
using Window = Avalonia.Controls.Window;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VardyParty.HomeUi.Views;
using VardyParty.Ports;

namespace VardyParty.Linux.Services;

/// <summary>
/// Linux has no MAUI file picker, so Choose WireGuard profile opens a dialog that takes the
/// profile either from a file (Avalonia storage provider, when the desktop offers one) or
/// pasted as text. The text sits only in the dialog's box: it is not bound, not logged, and
/// is cleared when the dialog closes.
/// </summary>
public sealed class LinuxVpnProfileInput : IVpnProfileInput
{
    public const string NoWindow = "The window is not ready to show the profile dialog.";

    public async Task<VpnProfileInputResult> RequestAsync(CancellationToken cancellationToken = default)
    {
        var entered = await Dispatcher.UIThread.InvokeAsync(ShowAsync);
        return entered.NoWindow
            ? VpnProfileInputResult.Failure(NoWindow)
            : VpnProfileInputResult.FromEntered(entered.Text);
    }

    private static async Task<(string? Text, bool NoWindow)> ShowAsync()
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
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            Height = 260,
            PlaceholderText = "Paste the WireGuard file here ([Interface] and [Peer]), or choose a file or QR image.",
        };
        var chooseFile = new Button { Content = "Choose file…" };
        var use = new Button { Content = "Use profile", IsDefault = false };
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
                    new TextBlock { Text = "Choose a WireGuard file or QR image, or paste the profile text.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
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

        chooseFile.Click += async (_, _) =>
        {
            try
            {
                var provider = dialog.StorageProvider;
                if (!provider.CanOpen)
                {
                    note.Text = "This desktop has no file chooser. Paste the profile text instead.";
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
                var conf = await VpnProfileFile.ReadAsync(stream);
                if (string.IsNullOrWhiteSpace(conf))
                {
                    note.Text = MauiVpnProfileInput.NotAProfile;
                    return;
                }

                box.Text = conf;
                note.Text = "";
            }
            catch (Exception ex)
            {
                note.Text = "The file chooser failed (" + ex.GetType().Name + "). Paste the profile text instead.";
            }
        };
        use.Click += (_, _) => dialog.Close(box.Text ?? "");
        cancel.Click += (_, _) => dialog.Close(null);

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
