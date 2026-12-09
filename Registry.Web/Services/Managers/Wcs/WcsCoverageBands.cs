using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;

namespace Registry.Web.Services.Managers.Wcs;

/// <summary>One band of a coverage: its 1-based position in the GetCoverage output and the name DescribeCoverage gives it.</summary>
public sealed record WcsBand(int Index, string Name);

/// <summary>
/// The bands of a coverage exactly as GetCoverage answers a GeoTIFF without a band subset: the one place that says how
/// many there are and what they are called, so that DescribeCoverage of WCS 1.0, 1.1 and 2.0 and the band subset of
/// each version (<see cref="WcsRangeSubsetParser"/>) cannot disagree. A client such as GDAL's WCS driver counts the
/// bands DescribeCoverage lists and refuses a GeoTIFF that has another number.
/// </summary>
/// <remarks>
/// The raster of the coverage lists its data bands; the render of a region without a band subset adds an alpha band
/// of its own when the raster has none (the pixels outside the raster, and its no-data, are transparent), so that band
/// is part of the coverage as well, named <see cref="AlphaName"/>. A band subset gets exactly the bands asked for and no
/// alpha. The render takes the last band of the raster as its alpha band when that band is an alpha band (the rule of
/// gdalwarp; an alpha band elsewhere is warped as data). The raster info tells it three ways: it leaves that band out of
/// the list of bands (a sensor it detects without a profile), names it Alpha, or gives it the colour interpretation
/// Alpha under the name of a profile that counts it among its bands (a 16-bit RGB raster with an alpha band matched by
/// a generic 4-band profile is listed Blue, Green, Red, NIR): that band is then listed as Alpha, the name a band subset
/// finds it by. The list is that of the GeoTIFF, the native format of the coverage: a PNG or a JPEG of a region shows
/// the first three bands as the map does.
/// </remarks>
public sealed class WcsCoverageBands
{
    /// <summary>The name of the alpha band GetCoverage adds to a raster that has none.</summary>
    public const string AlphaName = "alpha";

    /// <summary>
    /// The identifier of the range field of WCS 1.0 (<c>RangeSet</c>) and 1.1 (<c>Field</c>): the whole range, which
    /// is every band. A WCS 1.1 client (GDAL's) names it in every RangeSubset.
    /// </summary>
    public const string FieldIdentifier = "bands";

    /// <summary>
    /// The identifier of the axis whose keys are the names of the bands in WCS 1.0 (<c>axisDescription</c>) and 1.1
    /// (<c>Axis</c>). The keys are names, not the numbers 1, 2, 3 that GDAL reads as a request for one band at a time:
    /// that mode asks the alpha band alone, which the render cannot give.
    /// </summary>
    public const string AxisIdentifier = "band";

    private const string SourceAlphaName = "Alpha";

    private WcsCoverageBands(IReadOnlyList<WcsBand> bands, IReadOnlyList<string> rawNames, bool appendsAlpha)
    {
        Bands = bands;
        RawNames = rawNames;
        AppendsAlpha = appendsAlpha;
    }

    /// <summary>The bands of a whole GetCoverage answer, in order.</summary>
    public IReadOnlyList<WcsBand> Bands { get; }

    /// <summary>The number of bands of a GetCoverage answer without a band subset.</summary>
    public int Count => Bands.Count;

    /// <summary>True when the last band is the alpha band the render adds: the raster has no alpha band of its own.</summary>
    public bool AppendsAlpha { get; }

    // The names of the data bands as the raster calls them, so that a client that knows a name of the raster still finds it
    private IReadOnlyList<string> RawNames { get; }

    /// <summary>
    /// True when <paramref name="info"/> says what the bands are: a size, a band count and the names of the bands. A
    /// raster whose read gave less has no band list that GetCoverage would not contradict.
    /// </summary>
    public static bool IsDescribed(WcsRasterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return info.Width > 0 && info.Height > 0 && info.BandCount > 0 && info.BandNames.Count > 0 &&
               info.BandNames.Count <= info.BandCount;
    }

    /// <summary>The bands of the coverage whose raster read gave <paramref name="info"/>.</summary>
    public static WcsCoverageBands From(WcsRasterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var count = Math.Max(info.BandCount, info.BandNames.Count);
        var raw = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            // A band the list does not name is the alpha band of the raster: the last one
            raw.Add(i < info.BandNames.Count ? info.BandNames[i] : i == count - 1 ? SourceAlphaName : FormattableString.Invariant($"band{i + 1}"));
        }

        var hasAlpha = count > 0 && (info.BandNames.Count < count || IsAlpha(raw[^1]) ||
                                     IsAlpha(ColorInterpretationOf(info, count - 1)));
        // The alpha band of the raster goes by the name of what it is, not by the name of a profile that took it for data
        if (hasAlpha && !IsAlpha(raw[^1])) raw[^1] = SourceAlphaName;
        var appendsAlpha = count > 0 && !hasAlpha;

        var names = new List<string>(count + 1);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in appendsAlpha ? raw.Append(AlphaName) : raw)
            names.Add(Unique(OgcNames.ToNcName(name), taken));

        return new WcsCoverageBands([.. names.Select((name, i) => new WcsBand(i + 1, name))], raw, appendsAlpha);
    }

    private static bool IsAlpha(string? name) =>
        string.Equals(name, SourceAlphaName, StringComparison.OrdinalIgnoreCase);

    // The colour interpretation the raster info gives the band at the 0-based position, null when it gives none
    private static string? ColorInterpretationOf(WcsRasterInfo info, int position) =>
        info.ColorInterpretations is { } colours && position < colours.Count ? colours[position] : null;

    // Two bands of one raster can have one name (two grey bands): the others get a number, so that every name picks one band
    private static string Unique(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var n = 2; !taken.Add(candidate); n++)
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name}_{n}");
        return candidate;
    }

    /// <summary>The names of the bands DescribeCoverage lists, in the order of the GetCoverage answer.</summary>
    public IEnumerable<string> Names => Bands.Select(b => b.Name);

    /// <summary>
    /// The 1-based bands the band subset <paramref name="tokens"/> names, as a band list for the render: each token is
    /// the name DescribeCoverage gives a band (any case), the name of the raster for that band, or its number. Null
    /// when the subset is the whole coverage, which the render answers with all its bands (and its own alpha band).
    /// </summary>
    /// <param name="tokens">The names or numbers asked for, in order.</param>
    /// <param name="parameterName">The parameter of the version that carries the subset, for the exception.</param>
    /// <exception cref="OgcException">A token names no band (404 NoSuchField), a number is out of range, nothing
    /// was asked for, or the added alpha band is asked for without all the bands.</exception>
    public int[]? Resolve(IEnumerable<string> tokens, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        var resolved = new List<int>();
        foreach (var token in tokens)
        {
            if (string.IsNullOrWhiteSpace(token)) continue;

            // A number is a position, as the subset has always accepted it
            if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                if (Count > 0 && (index < 1 || index > Count))
                    throw new OgcException("InvalidParameterValue",
                        FormattableString.Invariant($"{parameterName} band index {index} is out of range [1,{Count}]"), 400,
                        parameterName);
                resolved.Add(index);
                continue;
            }

            resolved.Add(IndexOf(token) ?? throw new OgcException("NoSuchField",
                $"{parameterName} field '{token}' is not a band of this coverage", 404, parameterName));
        }

        if (resolved.Count == 0)
            throw new OgcException("InvalidParameterValue", $"{parameterName} did not resolve to any band", 400,
                parameterName);
        return ForRender(resolved, parameterName);
    }

    // The 1-based band a name gives: the name DescribeCoverage lists first, else the name of the raster
    private int? IndexOf(string name)
    {
        var listed = Bands.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
        if (listed is not null) return listed.Index;

        for (var i = 0; i < RawNames.Count; i++)
            if (string.Equals(RawNames[i], name, StringComparison.OrdinalIgnoreCase))
                return i + 1;
        return null;
    }

    // The render adds the alpha band of a coverage to a request without a band list and to nothing else, so the alpha
    // band that is added is asked for by asking for every band, in order: the render then answers as it does with no
    // subset. Any other subset with it would need an alpha band the raster does not have
    private int[]? ForRender(List<int> resolved, string parameterName)
    {
        if (!AppendsAlpha || !resolved.Contains(Count)) return [.. resolved];

        if (!resolved.SequenceEqual(Enumerable.Range(1, Count)))
            throw new OgcException("InvalidParameterValue",
                $"{parameterName}: the band '{AlphaName}' of this coverage can only be asked together with every band, " +
                "in order", 400, parameterName);
        return null;
    }
}
