using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace VardyParty.Linux.Services;

/// <summary>
/// What the profile box draws (Client#301, #320): the profile as written, with the keys as dots. The result has the
/// same length and line breaks as the text, so the cursor and selection still line up with what was typed. Only a
/// line that is recognised (a section, a comment, a known setting, or the start of a setting's name) is shown;
/// anything else may be part of a key, so it is all dots.
/// </summary>
public static partial class LinuxVpnProfileRedaction
{
    public const char Mask = '•';

    private static readonly System.Buffers.SearchValues<char> LineBreaks = System.Buffers.SearchValues.Create("\r\n\v\f\u0085\u2028\u2029");

    private static readonly string[] SettingNames =
    [
        "PrivateKey", "PresharedKey", "PublicKey", "Address", "DNS", "MTU", "ListenPort", "AllowedIPs", "Endpoint",
        "PersistentKeepalive", "Table", "SaveConfig", "FwMark", "PreUp", "PostUp", "PreDown", "PostDown",
    ];

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var drawn = text.ToCharArray();
        var start = 0;
        while (start < text.Length)
        {
            // Every character the layout can break a line on.
            var end = text.AsSpan(start).IndexOfAny(LineBreaks);
            end = end < 0 ? text.Length : start + end;
            RedactLine(drawn, text[start..end], start);
            start = end + 1;
        }

        return new string(drawn);
    }

    private static void RedactLine(char[] drawn, string line, int offset)
    {
        // Everything after the key's name, from the first character typed: also when commented out, misspaced
        // or run onto the same line as something else.
        var name = SecretName().Match(line);
        if (name.Success)
        {
            var value = name.Index + name.Length;
            while (value < line.Length && (char.IsWhiteSpace(line[value]) || line[value] is '=' or ':'))
            {
                value++;
            }

            Hide(drawn, offset, line, value, line.Length);

            // A whole key can also be written before its name.
            foreach (Match run in KeyLikeRun().Matches(line[..name.Index]))
            {
                Hide(drawn, offset, line, run.Index, run.Index + run.Length);
            }

            return;
        }

        if (!IsRecognised(line))
        {
            Hide(drawn, offset, line, 0, line.Length);
            return;
        }

        // A key somewhere it does not belong. A public key, straight after its own name, is not secret.
        var shown = PublicKeyValue().Match(line);
        foreach (Match run in KeyLikeRun().Matches(line))
        {
            if (!shown.Success || run.Index >= shown.Length)
            {
                Hide(drawn, offset, line, run.Index, run.Index + run.Length);
            }
        }
    }

    /// <summary>A section, a comment, "known name =", or the start of a known name still being typed.</summary>
    private static bool IsRecognised(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] is '[' or '#')
        {
            return true;
        }

        var equals = trimmed.IndexOf('=');
        return equals < 0
            ? SettingNames.Any(name => name.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            : SettingNames.Contains(trimmed[..equals].TrimEnd(), StringComparer.OrdinalIgnoreCase);
    }

    private static void Hide(char[] drawn, int offset, string line, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            if (!char.IsWhiteSpace(line[i]))
            {
                drawn[offset + i] = Mask;
            }
        }
    }
    [GeneratedRegex("(private|pre[ _-]*shared)[ _-]*key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^\s*publickey\s*=\s*[A-Za-z0-9+/]{0,43}=?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicKeyValue();

    // Twenty or more base64 characters: longer than any setting name ("PersistentKeepalive" is 19).
    [GeneratedRegex("[A-Za-z0-9+/]{20,}={0,2}")]
    private static partial Regex KeyLikeRun();
}
