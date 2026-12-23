using Avalonia.Controls;
using Avalonia.Media;
using VardyParty.Ports;

namespace VardyParty.Linux.Services;

/// <summary>
/// The dialog's profile box (Client#301). A profile holds a PrivateKey, so the box draws every character as a
/// dot, whether it was typed, pasted or read from a file, and will not copy it out. The line under it says which
/// profile is loaded. Avalonia only, so it is tested headless.
/// </summary>
public static class LinuxVpnProfileBox
{
    public const char Mask = '•';

    public static TextBox Create(TextBlock note, IVpnProfileValidator? validator)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            IsUndoEnabled = false,
            PasswordChar = Mask,
            TextWrapping = TextWrapping.Wrap,
            Height = 260,
            PlaceholderText = "Paste the WireGuard file here ([Interface] and [Peer]), or choose a file or QR image.",
        };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                note.Text = LinuxVpnProfileDialogPolicy.Summary(box.Text, validator);
            }
        };
        return box;
    }
}
