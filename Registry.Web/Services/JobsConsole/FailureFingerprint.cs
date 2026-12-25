using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// What two failures have in common: the error message without what differs from one run to the next (names, paths,
/// ids, numbers).
/// </summary>
internal static partial class FailureFingerprint
{
    // The patterns are linear on the messages they read, which are cut short; the limit guards that assumption
    private const int TimeoutMilliseconds = 1000;

    /// <summary><paramref name="message"/> with placeholders for what differs; null when it says nothing.</summary>
    public static string? Mask(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;

        // The order matters: a quoted name may hold anything, and a URL and a path hold ids and numbers
        var text = Quoted().Replace(message.Trim(), "${quote}<name>${quote}");
        text = Url().Replace(text, "<url>");
        text = Guid().Replace(text, "<id>");
        text = Path().Replace(text, "<path>");
        text = HexId().Replace(text, "<id>");
        return Number().Replace(text, "<n>");
    }

    /// <summary>A short id of the group of one tool, error type and masked message.</summary>
    public static string Of(string toolId, string? errorType, string? masked) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', toolId, errorType, masked))))[..16];

    // A quote that opens after no letter and closes before none, so that the apostrophe of "can't" is no quote
    [GeneratedRegex("""(?<![\w])(?<quote>["'`])(?:(?!\k<quote>)[^\r\n]|\k<quote>(?=\w))*\k<quote>(?![\w])""",
        RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex Quoted();

    [GeneratedRegex("""\b[A-Za-z][A-Za-z0-9+.-]*://[^\s"'`<>]+""", RegexOptions.CultureInvariant,
        TimeoutMilliseconds)]
    private static partial Regex Url();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant,
        TimeoutMilliseconds)]
    private static partial Regex Guid();

    // Anything with a separator in it: absolute or relative, of Unix or Windows
    [GeneratedRegex("""(?:\b[A-Za-z]:)?(?:[^\s"'`<>(),;:=\\/\[\]]*[\\/])+[^\s"'`<>(),;:=\\/\[\]]*""",
        RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex Path();

    // 0x…, or 8 or more hex digits with a digit among them, so that no word is taken for an id
    [GeneratedRegex(@"\b(?:0x[0-9a-fA-F]+|(?=[a-fA-F]*[0-9])[0-9a-fA-F]{8,})\b", RegexOptions.CultureInvariant,
        TimeoutMilliseconds)]
    private static partial Regex HexId();

    // A number with its unit: 900 MB and 1.5 GB are the same failure
    [GeneratedRegex(@"\d+(?:[.,]\d+)*(?:\s?(?:[KMGTP]i?B|bytes?|B|ms|min|s|h|px|%)(?![A-Za-z]))?",
        RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex Number();
}
