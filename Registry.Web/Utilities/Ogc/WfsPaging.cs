using System;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The paging of a WFS GetFeature or GetPropertyValue (OGC 09-025r2 §7.7.4.4, result paging), one rule for the key-value
/// and the XML requests and the one GetCapabilities states (<c>ImplementsResultPaging</c> TRUE, <c>CountDefault</c>):
/// a request without <c>COUNT</c> (WFS 2.0) or <c>MAXFEATURES</c> (WFS 1.1, read when there is no <c>COUNT</c>) gets
/// <see cref="CountDefault"/> features, a larger count is served as <see cref="CountMax"/>, and an answer that is not
/// the last page names the next one (<c>next</c>) and the previous one (<c>previous</c>), so a client that follows them
/// reads every feature. <c>RESULTTYPE=hits</c> asks for the number of features only. A value of a key-value request is
/// read with <see cref="OgcRequestParser.GetValue"/> (an empty one is refused), an attribute of an XML request is
/// null when the request has none; any other value that is not one of those the parameter takes is
/// InvalidParameterValue, never read as missing or as the nearest value.
/// </summary>
public static class WfsPaging
{
    /// <summary>The features of a page when the request names no count (<c>CountDefault</c> of GetCapabilities).</summary>
    public const int CountDefault = 1000;

    /// <summary>The most features of one page.</summary>
    public const int CountMax = 10000;

    private const string StartIndexKey = "STARTINDEX";
    private const string CountKey = "COUNT";
    private const string MaxFeaturesKey = "MAXFEATURES";

    /// <summary>The count of the page: <paramref name="count"/>, else <paramref name="maxFeatures"/>, else
    /// <see cref="CountDefault"/>, at most <see cref="CountMax"/> (null: not in the request).</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a count that is not a positive integer.</exception>
    public static int Count(string? count, string? maxFeatures)
    {
        var (key, text) = count != null ? (CountKey, count)
            : maxFeatures != null ? (MaxFeaturesKey, maxFeatures)
            : (CountKey, null);
        if (text == null)
            return CountDefault;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 1)
            throw new OgcException("InvalidParameterValue", $"{key} '{text}' is not a positive integer", 400, key);
        return Math.Min(value, CountMax);
    }

    /// <summary>The count of the page of a key-value request.</summary>
    public static int Count(IQueryCollection query) =>
        Count(OgcRequestParser.GetValue(query, CountKey), OgcRequestParser.GetValue(query, MaxFeaturesKey));

    /// <summary>The start index of the page, from 0 (0 when <paramref name="startIndex"/> is null: not in the
    /// request).</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a start index that is not a non-negative
    /// integer, as for a count that is not a positive one.</exception>
    public static int StartIndex(string? startIndex)
    {
        if (startIndex == null)
            return 0;
        if (!int.TryParse(startIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new OgcException("InvalidParameterValue",
                $"{StartIndexKey} '{startIndex}' is not a non-negative integer", 400, StartIndexKey);
        return value;
    }

    /// <summary>The start index of the page of a key-value request.</summary>
    public static int StartIndex(IQueryCollection query) =>
        StartIndex(OgcRequestParser.GetValue(query, StartIndexKey));

    /// <summary>The result type of a key-value request (<see cref="IsHits(string?)"/>).</summary>
    public static bool IsHits(IQueryCollection query) => IsHits(OgcRequestParser.GetValue(query, "RESULTTYPE", "resultType"));

    /// <summary>Whether <paramref name="resultType"/> asks for the number of features only (<c>hits</c>); null (not in
    /// the request) or <c>results</c> asks for the features.</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for another value.</exception>
    public static bool IsHits(string? resultType)
    {
        if (resultType == null || string.Equals(resultType, "results", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(resultType, "hits", StringComparison.OrdinalIgnoreCase))
            return true;
        throw new OgcException("InvalidParameterValue",
            $"resultType '{resultType}' is not supported (expected results or hits)", 400, "resultType");
    }

    /// <summary>
    /// The links of a page of <paramref name="count"/> features from <paramref name="startIndex"/> of the
    /// <paramref name="numberMatched"/> features of a key-value request: the next page while features are left, the
    /// previous one after the first. None for another request (an XML request has no URL to repeat).
    /// <para>
    /// The previous page of a page past the last feature is the last page that has features (the last
    /// <paramref name="count"/> of them), not the page just before it, which would be past the end too: WFS 2.0 (OGC
    /// 09-025r2 §7.7.4.4) names with <c>previous</c> the set of results before this one, and the features before an
    /// index past the end are those. When nothing matches there is no previous page.
    /// </para>
    /// </summary>
    public static WfsPageLinks Links(HttpRequest? request, int startIndex, int count, long numberMatched)
    {
        if (request == null || !HttpMethods.IsGet(request.Method))
            return WfsPageLinks.None;
        var next = (long)startIndex + count < numberMatched ? PageUrl(request, startIndex + count, count) : null;
        var previous = startIndex > 0 && numberMatched > 0
            ? PageUrl(request, PreviousStart(startIndex, count, numberMatched), count)
            : null;
        return new WfsPageLinks(next, previous);
    }

    // The page before startIndex, or the last page that has features when that one would be past the end too
    private static int PreviousStart(int startIndex, int count, long numberMatched) =>
        (int)Math.Max(0, Math.Min((long)startIndex - count, numberMatched - count));

    /// <summary>The URL of <paramref name="request"/> for the page from <paramref name="startIndex"/>: the same
    /// parameters, with its own start index and count (as COUNT) replaced.</summary>
    public static string PageUrl(HttpRequest request, int startIndex, int count)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = new QueryBuilder(request.Query
            .Where(p => !IsPagingKey(p.Key))
            .SelectMany(p => p.Value.Select(v => new System.Collections.Generic.KeyValuePair<string, string>(p.Key, v ?? string.Empty))))
        {
            { StartIndexKey, startIndex.ToString(CultureInfo.InvariantCulture) },
            { CountKey, count.ToString(CultureInfo.InvariantCulture) }
        };
        return UriHelper.BuildAbsolute(request.Scheme, request.Host, request.PathBase, request.Path, query.ToQueryString());
    }

    private static bool IsPagingKey(string key) =>
        string.Equals(key, StartIndexKey, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, CountKey, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, MaxFeaturesKey, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The <c>next</c> and <c>previous</c> pages of a WFS answer (null when there is none).</summary>
public sealed record WfsPageLinks(string? Next, string? Previous)
{
    /// <summary>No link.</summary>
    public static readonly WfsPageLinks None = new(null, null);
}
