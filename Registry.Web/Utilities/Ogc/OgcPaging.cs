using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The one paging rule of the feature services, WFS (<see cref="WfsPaging"/>: <c>COUNT</c>, <c>STARTINDEX</c>) and OGC
/// API – Features (<see cref="OgcApiFeaturesConformance.Paging"/>: <c>limit</c>, <c>offset</c>): a request without a
/// page size gets <see cref="DefaultCount"/> features, a larger one is served as <see cref="MaxCount"/>, a page starts
/// at a position from 0 among the features the request selects (DroneDB pages them in the order of their id, each on
/// exactly one page), and an answer names the page after it while features are left and the page before it after the
/// first, so a client that follows the links reads every feature. A value that is not one of those the parameter takes
/// is InvalidParameterValue with the parameter as locator, never read as missing or as the nearest value.
/// </summary>
public static class OgcPaging
{
    /// <summary>The features of a page when the request names no page size.</summary>
    public const int DefaultCount = 1000;

    /// <summary>The most features of one page.</summary>
    public const int MaxCount = 10000;

    /// <summary>The page size <paramref name="text"/> of the parameter <paramref name="key"/>: null (not in the
    /// request) is <see cref="DefaultCount"/>, a larger value than <see cref="MaxCount"/> is served as it.</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a value that is not a positive integer.</exception>
    public static int Count(string key, string? text)
    {
        if (text == null)
            return DefaultCount;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 1)
            throw new OgcException("InvalidParameterValue", $"{key} '{text}' is not a positive integer", 400, key);
        return Math.Min(value, MaxCount);
    }

    /// <summary>The position of the first feature of the page, from 0, of the parameter <paramref name="key"/>: null
    /// (not in the request) is 0.</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a value that is not a non-negative
    /// integer.</exception>
    public static int Start(string key, string? text)
    {
        if (text == null)
            return 0;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new OgcException("InvalidParameterValue", $"{key} '{text}' is not a non-negative integer", 400, key);
        return value;
    }

    /// <summary>
    /// The links of a page of <paramref name="count"/> features from <paramref name="start"/> of the
    /// <paramref name="numberMatched"/> features of a GET request: the next page while features are left, the
    /// previous one after the first. None for another request (a POST has no URL to repeat).
    /// <para>
    /// The previous page of a page past the last feature is the last page that has features (the last
    /// <paramref name="count"/> of them), not the page just before it, which would be past the end too: the results
    /// before an index past the end are those (WFS 2.0, OGC 09-025r2 §7.7.4.4). When nothing matches there is no
    /// previous page.
    /// </para>
    /// </summary>
    public static OgcPageLinks Links(HttpRequest? request, string origin, OgcPagingKeys keys, int start, int count,
        long numberMatched)
    {
        if (request == null || !HttpMethods.IsGet(request.Method))
            return OgcPageLinks.None;
        var next = (long)start + count < numberMatched ? PageUrl(request, origin, keys, start + count, count) : null;
        var previous = start > 0 && numberMatched > 0
            ? PageUrl(request, origin, keys, PreviousStart(start, count, numberMatched), count)
            : null;
        return new OgcPageLinks(next, previous);
    }

    // The page before start, or the last page that has features when that one would be past the end too
    private static int PreviousStart(int start, int count, long numberMatched) =>
        (int)Math.Max(0, Math.Min((long)start - count, numberMatched - count));

    /// <summary>The URL of <paramref name="request"/> for the page from <paramref name="start"/>: its path under the
    /// public address <paramref name="origin"/> (scheme and host), with the same parameters, its paging parameters
    /// (<paramref name="keys"/>, in any case) replaced by the start and the count.</summary>
    public static string PageUrl(HttpRequest request, string origin, OgcPagingKeys keys, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(keys);
        var query = new QueryBuilder(request.Query
            .Where(p => !keys.IsPagingKey(p.Key))
            .SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string>(p.Key, v ?? string.Empty))))
        {
            { keys.Start, start.ToString(CultureInfo.InvariantCulture) },
            { keys.Count, count.ToString(CultureInfo.InvariantCulture) }
        };
        return origin + request.Path.ToUriComponent() + query.ToQueryString().ToUriComponent();
    }
}

/// <summary>The paging parameters of a service: the start and the count a page URL sets, and the other keys that name a
/// page size (they are left out of a page URL, which names its count).</summary>
public sealed class OgcPagingKeys
{
    public OgcPagingKeys(string start, string count, params string[] otherCountKeys)
    {
        Start = start;
        Count = count;
        _keys = [start, count, .. otherCountKeys];
    }

    private readonly string[] _keys;

    /// <summary>The start of a page (<c>STARTINDEX</c>, <c>offset</c>).</summary>
    public string Start { get; }

    /// <summary>The size of a page (<c>COUNT</c>, <c>limit</c>).</summary>
    public string Count { get; }

    /// <summary>Whether <paramref name="key"/> is one of the paging parameters, in any case.</summary>
    public bool IsPagingKey(string key) => _keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The next and previous pages of an answer (null when there is none).</summary>
public sealed record OgcPageLinks(string? Next, string? Previous)
{
    /// <summary>No link.</summary>
    public static readonly OgcPageLinks None = new(null, null);
}
