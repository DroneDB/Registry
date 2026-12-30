using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Serilog.Core;
using Serilog.Events;

namespace Registry.Web.Utilities;

/// <summary>
/// The token of a share link or of an invitation is a secret, and it is in the address of its page (<c>/s/{token}</c>,
/// <c>/invite/{token}</c>): every property of a
/// log record that holds such a path, whoever wrote the record (the framework's request lines, the request log, an error),
/// is written without the token.
/// </summary>
public sealed partial class ShareLinkTokenRedaction : ILogEventEnricher
{
    private const string Redacted = "${page}***";

    // Long enough to leave short folder names called "s" alone, short enough to catch a token cut at its end
    [GeneratedRegex(@"(?<page>/(?:s|invite)/)[A-Za-z0-9]{16,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenInPath();

    /// <summary><paramref name="text"/> without the tokens of the link pages it names.</summary>
    public static string Redact(string text) =>
        text.Contains("/s/", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("/invite/", StringComparison.OrdinalIgnoreCase)
            ? TokenInPath().Replace(text, Redacted)
            : text;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        foreach (var (name, value) in logEvent.Properties.ToArray())
        {
            var text = value switch
            {
                ScalarValue { Value: string s } => s,
                ScalarValue { Value: PathString path } => path.Value,
                ScalarValue { Value: Uri uri } => uri.ToString(),
                _ => null
            };
            if (text == null)
                continue;

            var redacted = Redact(text);
            if (!ReferenceEquals(redacted, text))
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(redacted)));
        }
    }
}
