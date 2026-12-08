using System;
using System.Collections.Generic;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers.Wcs;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// Parses the per-version "give me a subset of bands" KVP shared by every
/// WCS handler:
///  • WCS 2.0 <c>RANGESUBSET</c> (comma-separated band names or 1-based indices, OGC 09-147r3 §8.3)
///  • WCS 1.1 <c>RangeSubset</c> (semi-colon list of <c>field[:interpolation][[axis[key,...]]]</c>, OGC 07-067r5)
///  • WCS 1.0 ad-hoc <c>BANDS</c> extension (comma-separated indices/names)
///
/// All variants funnel into a single normalised <c>int[]</c> of 1-based band
/// indices that <see cref="WcsCoverageService.RenderRegionAsync"/> can forward to
/// the native DdbWrapper. The names are those DescribeCoverage lists
/// (<see cref="WcsCoverageBands"/>), which owns what a name or a number means: a
/// version only has its own grammar here.
/// </summary>
public static class WcsRangeSubsetParser
{
    /// <summary>WCS 2.0 RANGESUBSET grammar: <c>name(,name)*</c>.</summary>
    public static int[]? ParseRangeSubset20(string? raw, WcsCoverageBands bands)
        => ParseCsv(raw, bands, "RANGESUBSET");

    /// <summary>
    /// WCS 1.1 RangeSubset grammar: <c>field(;field)*</c> where each <c>field</c> is
    /// <c>identifier[:interpolation][[axis[key,...]]]</c>. The field DescribeCoverage lists
    /// (<see cref="WcsCoverageBands.FieldIdentifier"/>) is the whole range, or the bands its axis
    /// (<see cref="WcsCoverageBands.AxisIdentifier"/>) keys name; any other identifier is a band by
    /// its name. The interpolation is not read: GDALWarp drives it uniformly via <c>-r bilinear</c>.
    /// </summary>
    public static int[]? ParseRangeSubset11(string? raw, WcsCoverageBands bands)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var items = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<string>();
        foreach (var item in items)
        {
            var open = item.IndexOf('[');
            var head = open < 0 ? item : item[..open];
            var colon = head.IndexOf(':');
            var field = (colon > 0 ? head[..colon] : head).Trim();

            if (!string.Equals(field, WcsCoverageBands.FieldIdentifier, StringComparison.OrdinalIgnoreCase))
                tokens.Add(field);
            else if (open >= 0)
                tokens.AddRange(AxisKeys11(item[open..]));
            else if (items.Length == 1)
                return null; // the field alone, with no axis, is the whole range
            else
                tokens.AddRange(bands.Names);
        }
        return bands.Resolve(tokens, "RangeSubset");
    }

    // The keys of "[axis[key,key]]", the axis being the one DescribeCoverage lists
    private static string[] AxisKeys11(string subset)
    {
        var inner = subset.Length > 2 && subset[^1] == ']' ? subset[1..^1] : string.Empty;
        var open = inner.IndexOf('[');
        if (open <= 0 || inner[^1] != ']')
            throw new OgcException("InvalidParameterValue",
                $"RangeSubset '{subset}' is malformed; expected [axis[key,...]]", 400, "RangeSubset");

        var axis = inner[..open].Trim();
        if (!string.Equals(axis, WcsCoverageBands.AxisIdentifier, StringComparison.OrdinalIgnoreCase))
            throw new OgcException("InvalidParameterValue",
                $"RangeSubset axis '{axis}' is not an axis of this coverage ('{WcsCoverageBands.AxisIdentifier}')",
                400, "RangeSubset");
        return inner[(open + 1)..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>WCS 1.0 BANDS extension: <c>name|index(,name|index)*</c>.</summary>
    public static int[]? ParseBands10(string? raw, WcsCoverageBands bands)
        => ParseCsv(raw, bands, "BANDS");

    private static int[]? ParseCsv(string? raw, WcsCoverageBands bands, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var tokens = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return bands.Resolve(tokens, paramName);
    }
}
