using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Registry.Web.Exceptions;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The time windows the requests of the console name: <c>1h</c>, <c>24h</c>, <c>7d</c> or <c>30d</c> back from now, or
/// <c>&lt;from&gt;..&lt;to&gt;</c> as ISO 8601 times, <c>from</c> included and <c>to</c> excluded. A time without an
/// offset is UTC.
/// </summary>
internal static class TimeWindows
{
    private const string Separator = "..";

    private static readonly (string Name, TimeSpan Length)[] Rolling =
    [
        ("1h", TimeSpan.FromHours(1)),
        ("24h", TimeSpan.FromHours(24)),
        ("7d", TimeSpan.FromDays(7)),
        ("30d", TimeSpan.FromDays(30))
    ];

    private static readonly string[] IsoFormats =
        ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    /// <summary>The window <paramref name="value"/> names, or null when it is empty.</summary>
    /// <exception cref="InvalidFieldException">It names no window (400 on <paramref name="field"/>).</exception>
    public static TimeWindow? Parse(string field, string? value, DateTime now)
    {
        if (string.IsNullOrEmpty(value)) return null;

        if (LengthOf(value) is { } length)
            return new TimeWindow(now - length);

        var parts = value.Split(Separator);
        if (parts.Length == 2 && Instant(parts[0]) is { } from && Instant(parts[1]) is { } to && from < to)
            return new TimeWindow(from, to);

        throw new InvalidFieldException(field,
            $"'{value}' is not a time window. Use one of: 1h, 24h, 7d, 30d, or <from>..<to> with from before to.");
    }

    /// <summary>The length of the rolling window <paramref name="name"/> names, for a request that takes only those.</summary>
    /// <exception cref="InvalidFieldException">It is none of <paramref name="allowed"/> (400 on <paramref name="field"/>).</exception>
    public static TimeSpan LengthOf(string field, string name, IReadOnlyCollection<string> allowed) =>
        allowed.Contains(name, StringComparer.Ordinal) && LengthOf(name) is { } length
            ? length
            : throw new InvalidFieldException(field,
                $"'{name}' is not a value of {field}. Use one of: {string.Join(", ", allowed)}.");

    private static TimeSpan? LengthOf(string name)
    {
        foreach (var rolling in Rolling)
            if (string.Equals(rolling.Name, name, StringComparison.Ordinal))
                return rolling.Length;
        return null;
    }

    private static DateTime? Instant(string value) =>
        DateTimeOffset.TryParseExact(value, IsoFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var instant)
            ? instant.UtcDateTime
            : null;
}
