using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VardyParty.HomeUi.Views;
using VardyParty.Ports;
using Button = Avalonia.Controls.Button;
using Dispatcher = Avalonia.Threading.Dispatcher;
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

        var (dialog, box, note, chooseFile, _) = LinuxVpnProfileDialog.Create(_validator);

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
