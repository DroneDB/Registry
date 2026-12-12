using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// DRY parser for OGC KVP query strings. Case-insensitive lookup, BBOX parsing with
/// WMS 1.3.0 EPSG:4326 axis-order awareness, version negotiation and parameter aliasing
/// (WFS 1.x typeName vs 2.0 typeNames, count vs maxFeatures, ...).
/// </summary>
public static class OgcRequestParser
{
    /// <summary>
    /// Case-insensitive query-string lookup, as sent: null when missing, empty when named without a value (the values
    /// of the operation are read with <see cref="GetValue"/>, which refuses that).
    /// When a key appears multiple times (or with different casings), the first
    /// non-empty value is returned (CITE test suites duplicate KVP names on purpose
    /// when probing case-insensitivity; OGC semantics treat the parameter as a
    /// single value, not a comma-joined list).
    /// </summary>
    public static string? Get(IQueryCollection q, string key)
    {
        string? firstMatch = null;
        foreach (var kv in q)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var v in kv.Value)
            {
                if (!string.IsNullOrEmpty(v))
                    return v;
            }
            firstMatch ??= kv.Value.ToString();
        }
        return firstMatch;
    }

    /// <summary>
    /// The value of a parameter of the operation (a size, a format, a CRS, a box, a count, a result type...): null when
    /// the request does not name it, so that it takes its default or is reported missing. A parameter named with an
    /// empty value (<c>WIDTH=</c>) is a value that is not one of those the parameter takes: it is refused, never read
    /// as missing (that would serve the default the client did not ask for). The keys that name the service, the
    /// operation and the version (SERVICE, REQUEST, VERSION, ACCEPTVERSIONS) are read with <see cref="Get"/>: without a
    /// value there is no operation, which OWS Common reports as a missing parameter.
    /// </summary>
    /// <param name="q">The query of the request.</param>
    /// <param name="key">The parameter, in any case.</param>
    /// <param name="locator">The locator of the refusal (the key when not given).</param>
    /// <exception cref="OgcException">InvalidParameterValue (400) for an empty value.</exception>
    public static string? GetValue(IQueryCollection q, string key, string? locator = null)
    {
        var v = Get(q, key);
        if (v != null && string.IsNullOrWhiteSpace(v))
            throw EmptyValue(key, locator);
        return v;
    }

    /// <summary>The value of a parameter that the operation requires (<see cref="GetValue"/>).</summary>
    /// <exception cref="OgcException">MissingParameterValue (400) when the request does not name it,
    /// InvalidParameterValue (400) for an empty value.</exception>
    public static string GetRequiredValue(IQueryCollection q, string key, string? locator = null) =>
        GetValue(q, key, locator) ?? throw new OgcException("MissingParameterValue",
            $"Missing required parameter '{locator ?? key}'", 400, locator ?? key);

    /// <summary>Every value of a parameter that the request may repeat (the SUBSET of WCS 2.0), none when it does
    /// not name it.</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) when one of them is empty.</exception>
    public static string[] GetValues(IQueryCollection q, string key)
    {
        var values = new List<string>();
        foreach (var kv in q)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var v in kv.Value)
            {
                if (string.IsNullOrWhiteSpace(v))
                    throw EmptyValue(key, null);
                values.Add(v);
            }
        }
        return [.. values];
    }

    private static OgcException EmptyValue(string key, string? locator) =>
        new("InvalidParameterValue", $"Parameter '{locator ?? key}' has an empty value", 400, locator ?? key);

    /// <summary>The value of the first of <paramref name="keys"/> (aliases) that the request names
    /// (<see cref="GetValue"/>).</summary>
    public static string? GetAny(IQueryCollection q, params string[] keys)
    {
        foreach (var key in keys)
        {
            var v = GetValue(q, key);
            if (v != null) return v;
        }
        return null;
    }

    /// <summary>The value of <paramref name="key"/>, which names the operation (REQUEST): without one, or with an empty
    /// one, MissingParameterValue.</summary>
    public static string GetRequired(IQueryCollection q, string key)
    {
        var v = Get(q, key);
        if (string.IsNullOrWhiteSpace(v))
            throw new OgcException("MissingParameterValue", $"Missing required parameter '{key}'", 400, key);
        return v;
    }

    /// <summary>
    /// The integer value of <paramref name="key"/> (<see cref="GetValue"/>), <paramref name="defaultValue"/> when the
    /// request does not name it. A value outside [<paramref name="min"/>, <paramref name="max"/>] is refused, never
    /// served as the nearest one, which is another request than the client's.
    /// </summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) for an empty value, one that is not an integer or one
    /// outside the range.</exception>
    public static int GetInt(IQueryCollection q, string key, int defaultValue, int min = int.MinValue, int max = int.MaxValue)
    {
        var v = GetValue(q, key);
        if (v == null) return defaultValue;
        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new OgcException("InvalidParameterValue", $"Parameter '{key}' is not an integer", 400, key);
        if (parsed < min || parsed > max)
            throw new OgcException("InvalidParameterValue", max == int.MaxValue
                ? FormattableString.Invariant($"Parameter '{key}' must be at least {min}")
                : FormattableString.Invariant($"Parameter '{key}' must be in [{min},{max}]"), 400, key);
        return parsed;
    }

    public static string[]? GetList(IQueryCollection q, string key, char sep = ',')
    {
        var v = Get(q, key);
        if (string.IsNullOrWhiteSpace(v)) return null;
        return v.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Parse a "minx,miny,maxx,maxy[,crs]" BBOX string.
    /// </summary>
    /// <param name="bboxStr">Raw BBOX value.</param>
    /// <param name="crsOverride">Optional CRS forced from CRS/SRS parameter.</param>
    /// <param name="wmsVersion">WMS version: "1.3.0" honors axis-order swap for EPSG:4326-family.</param>
    /// <returns>[minLon, minLat, maxLon, maxLat] always in lon/lat order, plus resolved CRS.</returns>
    public static (double[] Bbox, string Crs) ParseBbox(string? bboxStr, string? crsOverride = null, string? wmsVersion = null)
    {
        if (string.IsNullOrWhiteSpace(bboxStr))
            throw new OgcException("MissingParameterValue", "Missing BBOX", 400, "BBOX");

        var parts = bboxStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4 && parts.Length != 5)
            throw new OgcException("InvalidParameterValue", "BBOX must have 4 or 5 comma-separated values", 400, "BBOX");

        var raw = new double[4];
        for (var i = 0; i < 4; i++)
        {
            // "NaN" and "Infinity" parse as numbers but are no coordinate: they would reach the renderer and its cache key
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out raw[i]) ||
                !double.IsFinite(raw[i]))
                throw new OgcException("InvalidParameterValue", $"BBOX value '{parts[i]}' is not a finite number", 400,
                    "BBOX");
        }

        var crs = crsOverride;
        if (parts.Length == 5 && string.IsNullOrWhiteSpace(crs)) crs = parts[4];
        if (string.IsNullOrWhiteSpace(crs)) crs = "EPSG:4326";

        // WMS 1.3.0 axis-order quirk: EPSG:4326 is lat,lon (north,east).
        // Internally we always work lon,lat (minX,minY,maxX,maxY).
        var swap = IsLatLonOrder(crs, wmsVersion);
        var bbox = swap
            ? [raw[1], raw[0], raw[3], raw[2]]
            : raw;

        // WMS 1.3.0 Annex B.6: bbox is invalid when minx>=maxx or miny>=maxy.
        if (bbox[0] >= bbox[2] || bbox[1] >= bbox[3])
            throw new OgcException("InvalidParameterValue", "BBOX min must be < max", 400, "BBOX");

        return (bbox, crs);
    }

    /// <summary>
    /// The <c>bbox</c> of OGC API – Features (OGC 17-069r4 §7.15.3): four numbers, or six when the box has heights, in
    /// WGS 84 longitude and latitude (CRS84): <c>minLon,minLat,maxLon,maxLat</c> or
    /// <c>minLon,minLat,minHeight,maxLon,maxLat,maxHeight</c>. The features of this API have no heights, so those of a
    /// six-value box are read as numbers and then ignored. A box that crosses the antimeridian (minimum longitude above
    /// the maximum) is valid in the standard and is refused here, with the way to ask for it: a feature query selects one
    /// box, so the client asks for the two halves.
    /// </summary>
    /// <param name="value">The value of the parameter.</param>
    /// <param name="parameter">The name of the parameter, the locator of every refusal.</param>
    /// <returns><c>[minLon, minLat, maxLon, maxLat]</c>.</returns>
    /// <exception cref="OgcException">InvalidParameterValue (400) with the parameter as locator.</exception>
    public static double[] ParseApiBbox(string value, string parameter = "bbox")
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 && parts.Length != 6)
            throw new OgcException("InvalidParameterValue",
                $"{parameter} must have 4 or 6 comma-separated numbers (minLon,minLat,maxLon,maxLat, or with the heights " +
                "minLon,minLat,minHeight,maxLon,maxLat,maxHeight)", 400, parameter);

        var numbers = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            // "NaN" and "Infinity" parse as numbers but are no coordinate
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) ||
                !double.IsFinite(numbers[i]))
                throw new OgcException("InvalidParameterValue", $"{parameter} value '{parts[i]}' is not a finite number",
                    400, parameter);
        }

        var box = parts.Length == 4 ? numbers : [numbers[0], numbers[1], numbers[3], numbers[4]];
        if (box[0] > box[2])
            throw new OgcException("InvalidParameterValue",
                FormattableString.Invariant(
                    $"{parameter} crosses the antimeridian (minimum longitude {box[0]} above maximum longitude {box[2]}), which this API does not serve as one box: ask for {box[0]},{box[1]},180,{box[3]} and -180,{box[1]},{box[2]},{box[3]}"),
                400, parameter);
        if (box[0] >= box[2] || box[1] >= box[3])
            throw new OgcException("InvalidParameterValue", $"{parameter} minimum must be below its maximum", 400, parameter);
        return box;
    }

    /// <summary>
    /// True if the OGC version + CRS pair requires lat,lon axis order
    /// (WMS 1.3.0 + WFS 2.0.0 for geographic CRSs). The CRSs the services render follow
    /// <see cref="OgcCrs"/>: EPSG:4326 in any spelling is lat,lon, CRS84 in any spelling lon,lat.
    /// </summary>
    public static bool IsLatLonOrder(string? crs, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        // WMS 1.3.0 / WFS 2.0.0 use lat,lon. WMS 1.1.1 always lon,lat.
        if (!version.StartsWith("1.3", StringComparison.Ordinal) && !version.StartsWith("2.", StringComparison.Ordinal))
            return false;
        return OgcCrs.Parse(crs, shortCodeInAxisOrder: true) is { } known ? known.LatitudeFirst : IsGeographicCrs(crs);
    }

    private static readonly HashSet<string> GeographicCrsCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "EPSG:4326", "urn:ogc:def:crs:EPSG::4326",
        "EPSG:4269", "urn:ogc:def:crs:EPSG::4269"
    };

    public static bool IsGeographicCrs(string? crs) =>
        !string.IsNullOrWhiteSpace(crs) && GeographicCrsCodes.Contains(crs);

    /// <summary>Negotiate the closest supported version. WMS supports 1.3.0, 1.1.1.</summary>
    public static string NegotiateWmsVersion(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return "1.3.0";
        return requested switch
        {
            "1.1.1" => "1.1.1",
            _ => "1.3.0"
        };
    }
}
