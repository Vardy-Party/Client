using System.Text.RegularExpressions;

namespace VardyParty.Linux.Services;

/// <summary>
/// What the profile box draws (Client#301, #320): the profile as written, with the keys as dots. The result has the
/// same length and line breaks as the text, so the cursor and selection still line up with what was typed.
/// </summary>
public static partial class LinuxVpnProfileRedaction
{
    public const char Mask = '•';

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
            var end = text.AsSpan(start).IndexOfAny('\r', '\n');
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

            for (var i = value; i < line.Length; i++)
            {
                if (!char.IsWhiteSpace(line[i]))
                {
                    drawn[offset + i] = Mask;
                }
            }
        }

        // A key with no name in front of it (pasted alone, or wrapped onto its own line). The public key is not secret.
        if (PublicKeyLine().IsMatch(line))
        {
            return;
        }

        foreach (Match run in KeyLikeRun().Matches(line))
        {
            drawn.AsSpan(offset + run.Index, run.Length).Fill(Mask);
        }
    }

    [GeneratedRegex("(private|pre[ _-]*shared)[ _-]*key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^\s*public[ _-]*key\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicKeyLine();

    // Twenty or more base64 characters: longer than any setting name ("PersistentKeepalive" is 19).
    [GeneratedRegex("[A-Za-z0-9+/]{20,}={0,2}")]
    private static partial Regex KeyLikeRun();
}
