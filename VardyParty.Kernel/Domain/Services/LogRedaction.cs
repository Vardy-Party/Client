using System.Text.RegularExpressions;

namespace VardyParty.Kernel;

/// <summary>
/// Strips stream URLs out of free text before it is logged. Playlist and segment URLs carry
/// tokens in the path or query, so a log line keeps only <c>scheme://host/...</c>.
/// </summary>
public static partial class LogRedaction
{
    /// <summary>Longest redacted text a log line keeps.</summary>
    public const int MaxLength = 200;

    [GeneratedRegex(@"(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*)://(?<authority>[^\s/?#""'<>]*)[^\s""'<>]*", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    /// <summary>
    /// Replaces every absolute URL in <paramref name="text"/> with <c>scheme://host/...</c>
    /// (user-info, path, query and fragment are dropped) and cuts the result to
    /// <see cref="MaxLength"/> characters. Null stays null.
    /// </summary>
    public static string? RedactUrls(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var redacted = UrlPattern().Replace(text, match =>
        {
            var authority = match.Groups["authority"].Value;
            var at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                authority = authority[(at + 1)..];
            }

            return $"{match.Groups["scheme"].Value}://{authority}/...";
        });

        return redacted.Length <= MaxLength ? redacted : redacted[..MaxLength];
    }
}
