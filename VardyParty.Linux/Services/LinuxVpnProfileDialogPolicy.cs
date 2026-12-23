using System;
using System.Linq;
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
    public const string Hint = "Choose a WireGuard file or QR image, or paste the profile text (its keys are shown as dots). " + SubmitShortcutLabel + " uses it.";

    /// <summary>
    /// What the dialog says about the hidden text: the device and server of a profile the validator accepts, or the
    /// validator's reason. Built only from the device comment and the Endpoint line, never from a key.
    /// </summary>
    public static string Summary(string? text, IVpnProfileValidator? validator)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var reason = validator?.Validate(text);
        if (reason is not null)
        {
            return reason + ".";
        }

        string? device = null;
        string? server = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('#'))
            {
                var comment = line.TrimStart('#').Trim();
                if (comment.StartsWith("Device:", StringComparison.OrdinalIgnoreCase))
                {
                    device ??= Shown(comment["Device:".Length..]);
                }

                continue;
            }

            var split = line.IndexOf('=');
            if (split > 0 && line[..split].Trim().Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(split + 1)..].Trim();
                var colon = value.LastIndexOf(':');
                if (colon > 0 && ushort.TryParse(value[(colon + 1)..], out _))
                {
                    server ??= Shown(value);
                }
            }
        }

        var details = string.Join(", ", new[]
        {
            device is null ? null : "device " + device,
            server is null ? null : "server " + server,
        }.Where(part => part is not null));
        return details.Length == 0 ? "Profile entered." : "Profile entered: " + details + ".";
    }

    /// <summary>Null for text that is empty, too long for a name or host, or could be a key.</summary>
    private static string? Shown(string value)
    {
        var trimmed = value.Trim();
        var couldBeKey = trimmed.Length >= 43 && trimmed.EndsWith('=');
        return trimmed.Length is 0 or > 64 || couldBeKey ? null : trimmed;
    }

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
