using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using VardyParty.Ports;

namespace VardyParty.Linux.Services;

/// <summary>
/// The dialog's Choose file step (Client#301). Some desktops take seconds to answer, so the note says whether the
/// chooser or the file is being waited for. The chooser itself is passed in, so this is tested headless.
/// </summary>
public static class LinuxVpnProfileChooser
{
    public const string WaitingForChooser = "Waiting for the file chooser…";
    public const string ReadingFile = "Reading the file…";

    /// <param name="pick">Shows the chooser. Null when nothing was picked, else how to read the picked file.</param>
    public static async Task ChooseAsync(
        TextBox box,
        TextBlock note,
        IVpnProfileValidator? validator,
        Func<Task<Func<Task<VpnProfileInputResult>>?>> pick)
    {
        try
        {
            note.Text = WaitingForChooser;
            var readPicked = await pick();
            if (readPicked is null)
            {
                note.Text = LinuxVpnProfileDialogPolicy.Summary(box.Text, validator);
                return;
            }

            note.Text = ReadingFile;
            // Off the UI thread, so the line above is drawn while a QR image is decoded.
            var read = await Task.Run(readPicked);
            if (read.Kind == VpnProfileInputKind.Text)
            {
                box.Text = read.Conf;
                // The box only reports a change; the same file picked again must still replace the line above.
                note.Text = LinuxVpnProfileDialogPolicy.Summary(box.Text, validator);
            }
            else
            {
                note.Text = read.Error ?? LinuxVpnProfileDialogPolicy.Summary(box.Text, validator);
            }
        }
        catch (Exception ex)
        {
            note.Text = "The file chooser failed (" + ex.GetType().Name + "). Paste the profile text instead.";
        }
    }
}
