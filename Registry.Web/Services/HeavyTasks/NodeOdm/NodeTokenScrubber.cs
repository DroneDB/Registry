using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The one filter the text that comes from a node call passes before it reaches a log line, an exception message, a task
/// error or a user: it removes the token (the NodeODX token travels as <c>?token=</c> in the URL, which a node's error page
/// or a proxy may echo) and any <c>token=</c> parameter of a URL, whatever its value.
/// </summary>
public static partial class NodeTokenScrubber
{
    /// <summary>What replaces the token wherever it stood as plain text.</summary>
    public const string Replacement = "[removed]";

    // What an escaped spelling of a character starts with: a percent escape, a JSON escape, the plus of a space in a form
    private static readonly SearchValues<char> EscapeStarts = SearchValues.Create("%\\+");

    // A token parameter ends at the next parameter, a space, a quote, a bracket or the end of the URL. The first parameter
    // is matched with the ampersand that follows it when there is one, and is removed only then (see FirstParameterOf): a
    // pattern that required the ampersand would scan to the end of a run without one from every "?token=" in it, which is
    // quadratic in a body a node made of them, while this one always matches where it starts and the search goes on after it
    [GeneratedRegex("""\?token=[^&\s"'<>#)\]]*&?""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstParameter();

    [GeneratedRegex("""[?&]token=[^&\s"'<>#)\]]*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Parameter();

    [GeneratedRegex("""\btoken=[^&\s"'<>#)\]]*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bare();

    /// <summary>
    /// <paramref name="text"/> without the <c>token=</c> parameters of the URLs in it (the others stay in order, the
    /// separators kept right) and without <paramref name="token"/>, in every spelling a URL or a JSON text gives it: as it
    /// is, percent-encoded with upper or lower case hex digits (a space also as <c>+</c>), and JSON-escaped (<c>\u002B</c>
    /// or <c>\u002b</c>, <c>\/</c>), each character in any of them. Null stays null. The time it takes grows linearly with
    /// the length of the text, whatever the text is.
    /// </summary>
    /// <param name="text">The text of a log line, an exception or a node's answer.</param>
    /// <param name="token">The token of the call, when the caller has it; the parameter is removed whether or not it is given.</param>
    public static string? Scrub(string? text, string? token = null) => For(token)(text);

    /// <summary>
    /// <see cref="Scrub"/> of one token, for the many texts of one call (the lines of a task's output): the pattern of the
    /// spellings of the token is built once, the first time a text needs it, instead of once per text.
    /// </summary>
    /// <param name="token">The token of the call, when the caller has it; the parameter is removed whether or not it is given.</param>
    /// <returns>A function that scrubs a text as <see cref="Scrub"/> does; null stays null.</returns>
    public static Func<string?, string?> For(string? token)
    {
        Regex? spellings = null;
        return text =>
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var scrubbed = FirstParameter().Replace(text, FirstParameterOf);
            scrubbed = Parameter().Replace(scrubbed, "");
            scrubbed = Bare().Replace(scrubbed, "");

            if (string.IsNullOrEmpty(token))
                return scrubbed;

            scrubbed = scrubbed.Replace(token, Replacement, StringComparison.Ordinal);

            // A spelling other than the token as it is has an escape in it: the text without one needs no further search
            if (scrubbed.AsSpan().IndexOfAny(EscapeStarts) < 0)
                return scrubbed;

            spellings ??= new Regex(SpellingsPattern(token), RegexOptions.CultureInvariant);
            return spellings.Replace(scrubbed, Replacement);
        };
    }

    // A first parameter followed by others leaves the question mark to them; one that is the last is left to the next pattern,
    // which removes it with its question mark
    private static string FirstParameterOf(Match match) => match.Value.EndsWith('&') ? "?" : match.Value;

    // A pattern that matches the token whichever spelling each of its characters has: the character itself, the percent escape
    // of its UTF-8 bytes, the JSON escape of its UTF-16 units, the short JSON escape of a slash, a quote or a backslash, and the
    // plus of a space. Hex digits match in either case; the letters of the token itself are matched as they are
    private static string SpellingsPattern(string token)
    {
        var pattern = new StringBuilder();
        Span<byte> utf8 = stackalloc byte[4];
        Span<char> utf16 = stackalloc char[2];
        foreach (var rune in token.EnumerateRunes())
        {
            var spellings = new List<string>();

            var percent = new StringBuilder();
            var length = rune.EncodeToUtf8(utf8);
            foreach (var b in utf8[..length])
                percent.Append('%').Append(HexDigits(b.ToString("X2", CultureInfo.InvariantCulture)));
            spellings.Add(percent.ToString());

            var json = new StringBuilder();
            foreach (var unit in utf16[..rune.EncodeToUtf16(utf16)])
                json.Append(@"\\u").Append(HexDigits(((int)unit).ToString("X4", CultureInfo.InvariantCulture)));
            spellings.Add(json.ToString());

            if (rune.Value is '/' or '"' or '\\')
                spellings.Add(@"\\" + Regex.Escape(rune.ToString()));
            if (rune.Value == ' ')
                spellings.Add(@"\+");
            spellings.Add(Regex.Escape(rune.ToString()));

            pattern.Append("(?:").AppendJoin('|', spellings).Append(')');
        }

        return pattern.ToString();
    }

    // Hex digits that match in either case
    private static string HexDigits(string hex) => "(?i:" + hex + ")";
}
