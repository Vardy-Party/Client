using VardyParty.Ports;

namespace VardyParty.Linux.Services;

/// <summary>What the WireGuard profile dialog does with the pasted text (Client#253).</summary>
/// <param name="Accept">True when the dialog closes with the text.</param>
/// <param name="Note">The reason shown in the dialog when the text is refused; empty otherwise.</param>
public readonly record struct LinuxVpnProfileDecision(bool Accept, string Note);

/// <summary>
/// The dialog's keyboard and accept rules, free of Avalonia types so they are unit tested.
/// The window sees the key in the tunnelling phase (before the multi-line box turns Enter into a
/// new line); plain Enter is never submit.
/// </summary>
public static class LinuxVpnProfileDialogPolicy
{
    /// <summary>The shortcut as the user reads it; the hint is built from it and <see cref="IsSubmitKey"/> accepts exactly it.</summary>
    public const string SubmitShortcutLabel = "Ctrl+Enter";

    /// <summary>The hint under the dialog title.</summary>
    public const string Hint = "Choose a WireGuard file or QR image, or paste the profile text. " + SubmitShortcutLabel + " uses it.";

    /// <summary>
    /// True for Ctrl+Enter: submit. <paramref name="isEnterKey"/> is Return or the keypad Enter (Avalonia's
    /// <c>Key.Enter</c> is the alias of both). Shift and Alt do not stop it; Meta (Super) does, and plain Enter
    /// is a new line in the box.
    /// </summary>
    public static bool IsSubmitKey(bool isEnterKey, bool control, bool shift = false, bool alt = false, bool meta = false) =>
        isEnterKey && control && !meta;

    /// <summary>
    /// The shortcut's decision: like <see cref="Decide"/>, except that empty or blank text is ignored (the dialog stays
    /// open, no note) so a stray Ctrl+Enter cannot dismiss it; only the Use button gives the empty "no profile" answer.
    /// </summary>
    public static LinuxVpnProfileDecision DecideFromShortcut(string? text, IVpnProfileValidator? validator) =>
        string.IsNullOrWhiteSpace(text)
            ? new LinuxVpnProfileDecision(false, string.Empty)
            : Decide(text, validator);

    /// <summary>
    /// Accept the text, or refuse it with the validator's reason (the text stays in the box). Empty text is
    /// accepted: it is the "no profile" answer the caller already handles.
    /// </summary>
    public static LinuxVpnProfileDecision Decide(string? text, IVpnProfileValidator? validator)
    {
        var value = text ?? string.Empty;
        if (validator is not null && !string.IsNullOrWhiteSpace(value))
        {
            var reason = validator.Validate(value);
            if (reason is not null)
            {
                return new LinuxVpnProfileDecision(false, reason + ".");
            }
        }

        return new LinuxVpnProfileDecision(true, string.Empty);
    }
}
