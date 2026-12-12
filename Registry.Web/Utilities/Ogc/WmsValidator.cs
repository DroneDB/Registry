using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// WMS 1.3.0 / 1.1.1 request validation. All checks throw
/// <see cref="OgcException"/> with the appropriate OGC exception code so
/// <see cref="OgcExceptionFilter"/> can serialize them to ServiceExceptionReport.
///
/// Centralizing these checks here lets the controller fail fast (before BBOX parsing)
/// and lets the manager assert post-conditions defensively. The same whitelist is
/// surfaced by GetCapabilities so the advertised contract matches enforcement (the styles of a
/// raster come from libddb, see <see cref="ResolveIndexStyle"/>).
/// </summary>
public static class WmsValidator
{
    /// <summary>The CRSs GetCapabilities lists for every layer; each is one that <see cref="ResolveCrs"/> renders.</summary>
    public static readonly string[] SupportedCrs = OgcCrs.SupportedNames;
    public static readonly string[] SupportedMapFormats = ["image/png", "image/jpeg", "image/webp"];
    public static readonly string[] SupportedInfoFormats =
        ["application/json", "text/xml", "application/xml", "text/html", "text/plain"];

    public const int MinDim = 1;
    public const int MaxDim = 4096;

    public static void ValidateCrs(string? crs) => ResolveCrs(crs);

    /// <summary>
    /// The CRS of CRS (1.3.0) or SRS (1.1.1) as libddb renders it (<see cref="OgcCrs.Code"/>): one of
    /// <see cref="SupportedCrs"/> in any spelling, <c>CRS:84</c> as WGS 84. The axis order of the BBOX is
    /// <see cref="OgcRequestParser.ParseBbox"/>'s.
    /// </summary>
    /// <exception cref="OgcException">MissingParameterValue without a CRS, InvalidCRS (400) for a CRS the server does
    /// not render, with the list of those it does.</exception>
    public static OgcCrs ResolveCrs(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
            throw new OgcException("MissingParameterValue", "CRS/SRS is required", 400, "CRS");
        return OgcCrs.Parse(crs) ?? throw new OgcException("InvalidCRS",
            $"CRS '{crs}' is not supported; use one of {string.Join(", ", SupportedCrs)}", 400, "CRS");
    }

    public static void ValidateMapFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            throw new OgcException("MissingParameterValue", "FORMAT is required", 400, "FORMAT");
        if (!SupportedMapFormats.Any(f => string.Equals(f, format, StringComparison.OrdinalIgnoreCase)))
            throw new OgcException("InvalidFormat", $"FORMAT '{format}' is not supported", 400, "FORMAT");
    }

    public static void ValidateInfoFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            throw new OgcException("MissingParameterValue", "INFO_FORMAT is required", 400, "INFO_FORMAT");
        if (!SupportedInfoFormats.Any(f => string.Equals(f, format, StringComparison.OrdinalIgnoreCase)))
            throw new OgcException("InvalidFormat", $"INFO_FORMAT '{format}' is not supported", 400, "INFO_FORMAT");
    }

    public static void ValidateDimensions(int width, int height)
    {
        if (width < MinDim || width > MaxDim)
            throw new OgcException("InvalidParameterValue",
                FormattableString.Invariant($"WIDTH must be in [{MinDim},{MaxDim}]"), 400, "WIDTH");
        if (height < MinDim || height > MaxDim)
            throw new OgcException("InvalidParameterValue",
                FormattableString.Invariant($"HEIGHT must be in [{MinDim},{MaxDim}]"), 400, "HEIGHT");
    }

    /// <summary>
    /// TRANSPARENT of a GetMap (WMS 1.3.0 §7.3.3.9): <c>TRUE</c> or <c>FALSE</c> in any case, false when the request does
    /// not name it. Any other value is refused, never read as false (a client that wrote <c>maybe</c> would get an
    /// opaque map it did not ask for).
    /// </summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) with TRANSPARENT as locator.</exception>
    public static bool ParseTransparent(string? value)
    {
        if (value == null || string.Equals(value, "FALSE", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(value, "TRUE", StringComparison.OrdinalIgnoreCase)) return true;
        throw new OgcException("InvalidParameterValue", $"TRANSPARENT '{value}' must be TRUE or FALSE", 400,
            "TRANSPARENT");
    }

    /// <summary>
    /// BGCOLOR of a GetMap (WMS 1.3.0 §7.3.3.9): a colour as <c>0xRRGGBB</c> (six hexadecimal digits after <c>0x</c>),
    /// not named in the request when null. Another value is refused, never painted as white.
    /// </summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) with BGCOLOR as locator.</exception>
    public static void ValidateBackground(string? value)
    {
        if (value == null) return;
        if (value.Length == 8 && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
            return;
        throw new OgcException("InvalidParameterValue", $"BGCOLOR '{value}' must be a colour as 0xRRGGBB", 400,
            "BGCOLOR");
    }

    public static void ValidateLayers(string[]? layers)
    {
        if (layers == null || layers.Length == 0)
            throw new OgcException("MissingParameterValue", "LAYERS is required", 400, "LAYERS");
    }

    /// <summary>The natural-colour style: an empty STYLES entry or <c>default</c>.</summary>
    public static bool IsDefaultStyle(string? style) =>
        string.IsNullOrEmpty(style) || string.Equals(style, "default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A non-default STYLES entry of a raster layer: one of the spectral indices libddb lists for that raster
    /// (<paramref name="supportedIndexes"/>, <see cref="Registry.Ports.DroneDB.RasterIndexLayer"/>), the same
    /// list GetCapabilities advertises. libddb owns which indices a raster can render; nothing here knows their names.
    /// </summary>
    /// <returns>The index as libddb names it (the case of the request does not matter).</returns>
    /// <exception cref="OgcException">StyleNotDefined: the raster has no such style.</exception>
    public static string ResolveIndexStyle(string style, string layerName, IReadOnlyCollection<string> supportedIndexes)
    {
        var index = supportedIndexes.FirstOrDefault(i => string.Equals(i, style, StringComparison.OrdinalIgnoreCase));
        return index ?? throw new OgcException("StyleNotDefined",
            $"Style '{style}' is not defined for layer '{layerName}'", 400, "STYLES");
    }
}
