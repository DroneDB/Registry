using System;
using Microsoft.AspNetCore.Http;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The paging of a WFS GetFeature or GetPropertyValue (OGC 09-025r2 §7.7.4.4, result paging), one rule for the key-value
/// and the XML requests and the one GetCapabilities states (<c>ImplementsResultPaging</c> TRUE, <c>CountDefault</c>):
/// the rule of <see cref="OgcPaging"/>, which OGC API – Features pages by too, with the WFS parameters. A request without
/// <c>COUNT</c> (WFS 2.0) or <c>MAXFEATURES</c> (WFS 1.1, read when there is no <c>COUNT</c>) gets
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
    public const int CountDefault = OgcPaging.DefaultCount;

    /// <summary>The most features of one page.</summary>
    public const int CountMax = OgcPaging.MaxCount;

    private const string StartIndexKey = "STARTINDEX";
    private const string CountKey = "COUNT";
    private const string MaxFeaturesKey = "MAXFEATURES";

    /// <summary>The paging parameters of a WFS request: a page URL sets STARTINDEX and COUNT and drops MAXFEATURES.</summary>
    public static readonly OgcPagingKeys Keys = new(StartIndexKey, CountKey, MaxFeaturesKey);

    /// <summary>The count of the page: <paramref name="count"/>, else <paramref name="maxFeatures"/>, else
    /// <see cref="CountDefault"/>, at most <see cref="CountMax"/> (null: not in the request).</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a count that is not a positive integer.</exception>
    public static int Count(string? count, string? maxFeatures) =>
        count != null || maxFeatures == null
            ? OgcPaging.Count(CountKey, count)
            : OgcPaging.Count(MaxFeaturesKey, maxFeatures);

    /// <summary>The count of the page of a key-value request.</summary>
    public static int Count(IQueryCollection query) =>
        Count(OgcRequestParser.GetValue(query, CountKey), OgcRequestParser.GetValue(query, MaxFeaturesKey));

    /// <summary>The start index of the page, from 0 (0 when <paramref name="startIndex"/> is null: not in the
    /// request).</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for a start index that is not a non-negative
    /// integer, as for a count that is not a positive one.</exception>
    public static int StartIndex(string? startIndex) => OgcPaging.Start(StartIndexKey, startIndex);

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

    /// <summary>The links of a page of <paramref name="count"/> features from <paramref name="startIndex"/> of the
    /// <paramref name="numberMatched"/> features of a key-value request (<see cref="OgcPaging.Links"/>).</summary>
    public static OgcPageLinks Links(HttpRequest? request, string origin, int startIndex, int count, long numberMatched) =>
        OgcPaging.Links(request, origin, Keys, startIndex, count, numberMatched);

    /// <summary>The URL of <paramref name="request"/> for the page from <paramref name="startIndex"/>: the same
    /// parameters, with its own start index and count (as COUNT) replaced.</summary>
    public static string PageUrl(HttpRequest request, string origin, int startIndex, int count) =>
        OgcPaging.PageUrl(request, origin, Keys, startIndex, count);
}
