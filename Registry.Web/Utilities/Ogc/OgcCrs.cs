using System;
using System.Text.RegularExpressions;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// A CRS that an OGC request (WMS, WCS, WFS) can name, the ones the services list: WGS 84 (<see cref="Wgs84Code"/>) and
/// Web Mercator (<see cref="WebMercatorCode"/>), in every spelling; and the order in which a reference to it writes the
/// coordinates. The one place where a reference becomes the code libddb renders: libddb (PROJ) reads an authority code,
/// and does not know <c>CRS:84</c>, so a reference never reaches it as the client wrote it.
/// <para>
/// OWS Common 1.1, which WCS 1.1 follows, and WMS 1.3.0 write the coordinates in the order of the axes of the CRS:
/// <c>urn:ogc:def:crs:EPSG::4326</c> and <c>http://www.opengis.net/def/crs/EPSG/0/4326</c> are latitude first; CRS84
/// (<c>CRS:84</c>, <c>OGC:CRS84</c>, <c>CRS84</c>, <c>urn:ogc:def:crs:OGC:1.3:CRS84</c>,
/// <c>http://www.opengis.net/def/crs/OGC/1.3/CRS84</c>, QGIS's <c>urn:ogc:def:crs:CRS::84</c>) is always longitude first,
/// WGS 84 with its axes swapped. The short <c>EPSG:4326</c> is longitude first in WCS 1.0, WCS 1.1 and WMS 1.1.1, and
/// latitude first in WMS 1.3.0 and WFS 2.0 (<see cref="Parse(string?, bool)"/>). The coordinates this service works with
/// are always east then north (<see cref="EastNorth"/>).
/// </para>
/// </summary>
/// <param name="Code">The authority code libddb reads: <see cref="Wgs84Code"/> or <see cref="WebMercatorCode"/>.</param>
/// <param name="LatitudeFirst">The reference writes latitude (north) before longitude (east).</param>
public sealed partial record OgcCrs(string Code, bool LatitudeFirst)
{
    public const string Wgs84Code = "EPSG:4326";
    public const string WebMercatorCode = "EPSG:3857";

    /// <summary>The short name of CRS84, WGS 84 with longitude first, that WMS lists.</summary>
    public const string Crs84Name = "CRS:84";

    /// <summary>The URN of CRS84, WGS 84 with longitude first.</summary>
    public const string Crs84Urn = "urn:ogc:def:crs:OGC:1.3:CRS84";

    /// <summary>The URN of EPSG:4326, WGS 84 with latitude first.</summary>
    public const string Epsg4326Urn = "urn:ogc:def:crs:EPSG::4326";

    /// <summary>The URN of EPSG:3857, Web Mercator, easting first.</summary>
    public const string Epsg3857Urn = "urn:ogc:def:crs:EPSG::3857";

    /// <summary>WGS 84, longitude first.</summary>
    public static OgcCrs Crs84 { get; } = new(Wgs84Code, false);

    /// <summary>WGS 84, latitude first (EPSG:4326 by its URN).</summary>
    public static OgcCrs Epsg4326 { get; } = new(Wgs84Code, true);

    /// <summary>Web Mercator, in metres, easting first.</summary>
    public static OgcCrs WebMercator { get; } = new(WebMercatorCode, false);

    /// <summary>The CRSs DescribeCoverage of WCS 1.1 lists, by URN, the native one (CRS84) first.</summary>
    public static readonly string[] SupportedUrns11 = [Crs84Urn, Epsg4326Urn, Epsg3857Urn];

    /// <summary>The CRSs by their short names, as WMS lists them and as a refusal names them.</summary>
    public static readonly string[] SupportedNames = [Wgs84Code, WebMercatorCode, Crs84Name];

    // The radius of the sphere of Web Mercator, and the latitude it ends at (the square of its world)
    private const double EarthRadius = 6378137.0;
    private const double MaxMercatorLatitude = 85.0511287798066;

    // urn:ogc:def:crs:<authority>:<version>:<code>, the version may be empty (urn:ogc:def:crs:EPSG::4326)
    [GeneratedRegex(@"^urn:ogc:def:crs:(?<authority>[^:]+):[^:]*:(?<code>[^:]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex CrsUrn();

    // http://www.opengis.net/def/crs/<authority>/<version>/<code>
    [GeneratedRegex(@"^https?://www\.opengis\.net/def/crs/(?<authority>[^/]+)/[^/]+/(?<code>[^/]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex CrsUrl();

    /// <summary>
    /// The CRS a reference names, with the order it writes coordinates in; null for a CRS this service does not
    /// support. An URN or an URL of the EPSG register writes them in the order of the axes of the CRS (latitude first
    /// for EPSG:4326). A short code writes CRS84 longitude first, and <c>EPSG:4326</c> longitude first too unless
    /// <paramref name="shortCodeInAxisOrder"/> (WMS 1.3.0, WFS 2.0), where it is latitude first like its URN.
    /// </summary>
    public static OgcCrs? Parse(string? reference, bool shortCodeInAxisOrder = false)
    {
        if (!TrySplit(reference, out var authority, out var code, out var longForm)) return null;

        // CRS84 by its OGC name (OGC:CRS84, CRS84) and by the old CRS:84; QGIS writes the latter as urn:ogc:def:crs:CRS::84
        if (IsCrs84(authority, code)) return Crs84;
        if (!authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase)) return null;
        return code switch
        {
            "4326" => longForm || shortCodeInAxisOrder ? Epsg4326 : Crs84,
            "3857" or "900913" or "3785" => WebMercator,
            _ => null
        };
    }

    /// <summary>Whether <paramref name="reference"/> names WGS 84, in any spelling and axis order.</summary>
    public static bool IsWgs84(string? reference) => Parse(reference)?.Code == Wgs84Code;

    /// <summary>
    /// The CRS of the output of a render (WCS 1.0 RESPONSE_CRS, WCS 2.0 OUTPUTCRS) that <paramref name="reference"/>
    /// names, null when it names none: a CRS of <see cref="Parse(string?, bool)"/> as its code, and any other EPSG code,
    /// in any spelling, as <c>EPSG:n</c>, which libddb renders as PROJ knows it (a UTM zone, for one).
    /// </summary>
    /// <param name="reference">The value of the parameter.</param>
    /// <param name="parameter">The name of the parameter, for the exception.</param>
    /// <exception cref="OgcException">InvalidParameterValue (400): the reference is neither (<see cref="OgcOutputCrs.Unsupported"/>).</exception>
    public static OgcOutputCrs? ParseOutput(string? reference, string parameter)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var text = reference.Trim();
        if (Parse(text) is { } known) return new OgcOutputCrs(text, parameter, known.Code);
        if (TrySplit(text, out var authority, out var code, out _) &&
            authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase) && IsDigits(code))
            return new OgcOutputCrs(text, parameter, "EPSG:" + code);
        throw new OgcOutputCrs(text, parameter, string.Empty).Unsupported();
    }

    // The authority and the code of a reference, and whether it is an URN or URL (written in the order of the axes of
    // the CRS) rather than a short code
    private static bool TrySplit(string? reference, out string authority, out string code, out bool longForm)
    {
        authority = code = string.Empty;
        longForm = false;
        if (string.IsNullOrWhiteSpace(reference)) return false;
        var text = reference.Trim();

        if (text.Equals("CRS84", StringComparison.OrdinalIgnoreCase))
        {
            (authority, code) = ("OGC", "CRS84");
            return true;
        }

        var match = CrsUrn().Match(text);
        if (!match.Success) match = CrsUrl().Match(text);
        if (match.Success)
        {
            (authority, code, longForm) = (match.Groups["authority"].Value, match.Groups["code"].Value, true);
            return true;
        }

        var colon = text.IndexOf(':');
        if (colon <= 0 || colon == text.Length - 1) return false;
        (authority, code) = (text[..colon], text[(colon + 1)..]);
        return true;
    }

    private static bool IsCrs84(string authority, string code) =>
        (authority.Equals("OGC", StringComparison.OrdinalIgnoreCase) && code.Equals("CRS84", StringComparison.OrdinalIgnoreCase))
        || (authority.Equals("CRS", StringComparison.OrdinalIgnoreCase) && code == "84");

    private static bool IsDigits(string text)
    {
        foreach (var c in text)
            if (c is < '0' or > '9') return false;
        return text.Length > 0;
    }

    /// <summary>A box <c>[min1, min2, max1, max2]</c> written in the order of this reference, east then north.</summary>
    public double[] EastNorth(double[] written) =>
        LatitudeFirst ? [written[1], written[0], written[3], written[2]] : [.. written];

    /// <summary>A box east then north written in the order of this reference (<see cref="EastNorth"/> reversed).</summary>
    public double[] Written(double[] eastNorth) => EastNorth(eastNorth);

    /// <summary>
    /// The box <paramref name="eastNorth"/> of this CRS in <paramref name="target"/>, east then north. Between WGS 84 and
    /// Web Mercator each axis converts by itself, so the box of a box is exact.
    /// </summary>
    public double[] Project(double[] eastNorth, OgcCrs target)
    {
        if (Code == target.Code) return [.. eastNorth];
        return Code == WebMercatorCode
            ? [Longitude(eastNorth[0]), Latitude(eastNorth[1]), Longitude(eastNorth[2]), Latitude(eastNorth[3])]
            : [Easting(eastNorth[0]), Northing(eastNorth[1]), Easting(eastNorth[2]), Northing(eastNorth[3])];
    }

    private static double Easting(double longitude) => EarthRadius * longitude * Math.PI / 180;

    private static double Northing(double latitude)
    {
        var clamped = Math.Clamp(latitude, -MaxMercatorLatitude, MaxMercatorLatitude) * Math.PI / 180;
        return EarthRadius * Math.Log(Math.Tan(Math.PI / 4 + clamped / 2));
    }

    private static double Longitude(double easting) => easting / EarthRadius * 180 / Math.PI;

    private static double Latitude(double northing) =>
        (2 * Math.Atan(Math.Exp(northing / EarthRadius)) - Math.PI / 2) * 180 / Math.PI;
}
