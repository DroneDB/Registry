using System;
using System.Text.RegularExpressions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// A CRS that a WCS request can name for its bounding box or its output grid, the ones DescribeCoverage lists: WGS 84
/// (<see cref="Wgs84Code"/>) and Web Mercator (<see cref="WebMercatorCode"/>); and the order in which a reference to it
/// writes the coordinates. OWS Common 1.1, which WCS 1.1 follows, writes them in the order of the axes of the CRS:
/// <c>urn:ogc:def:crs:EPSG::4326</c> and <c>http://www.opengis.net/def/crs/EPSG/0/4326</c> are latitude first; CRS84
/// (<c>urn:ogc:def:crs:OGC:1.3:CRS84</c>, <c>CRS:84</c>) is longitude first, and so is the short <c>EPSG:4326</c> of
/// WCS 1.0 and of the clients that send it the way WMS 1.1 reads it. The coordinates this service works with are
/// always east then north (<see cref="EastNorth"/>).
/// </summary>
/// <param name="Code">The authority code libddb reads: <see cref="Wgs84Code"/> or <see cref="WebMercatorCode"/>.</param>
/// <param name="LatitudeFirst">The reference writes latitude (north) before longitude (east).</param>
public sealed partial record WcsCrs(string Code, bool LatitudeFirst)
{
    public const string Wgs84Code = "EPSG:4326";
    public const string WebMercatorCode = "EPSG:3857";

    /// <summary>The URN of CRS84, WGS 84 with longitude first.</summary>
    public const string Crs84Urn = "urn:ogc:def:crs:OGC:1.3:CRS84";

    /// <summary>The URN of EPSG:4326, WGS 84 with latitude first.</summary>
    public const string Epsg4326Urn = "urn:ogc:def:crs:EPSG::4326";

    /// <summary>The URN of EPSG:3857, Web Mercator, easting first.</summary>
    public const string Epsg3857Urn = "urn:ogc:def:crs:EPSG::3857";

    /// <summary>WGS 84, longitude first.</summary>
    public static WcsCrs Crs84 { get; } = new(Wgs84Code, false);

    /// <summary>WGS 84, latitude first (EPSG:4326 by its URN).</summary>
    public static WcsCrs Epsg4326 { get; } = new(Wgs84Code, true);

    /// <summary>Web Mercator, in metres, easting first.</summary>
    public static WcsCrs WebMercator { get; } = new(WebMercatorCode, false);

    /// <summary>The CRSs DescribeCoverage of WCS 1.1 lists, by URN, the native one (CRS84) first.</summary>
    public static readonly string[] SupportedUrns11 = [Crs84Urn, Epsg4326Urn, Epsg3857Urn];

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
    /// for EPSG:4326); a short code (<c>EPSG:4326</c>, <c>CRS:84</c>) writes longitude first, as WCS 1.0 reads it.
    /// </summary>
    public static WcsCrs? Parse(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var text = reference.Trim();

        if (text.Equals("CRS84", StringComparison.OrdinalIgnoreCase)) return Crs84;
        var match = CrsUrn().Match(text);
        if (!match.Success) match = CrsUrl().Match(text);
        if (match.Success)
            return FromAuthority(match.Groups["authority"].Value, match.Groups["code"].Value, axisOrderOfTheCrs: true);

        var colon = text.IndexOf(':');
        return colon > 0 ? FromAuthority(text[..colon], text[(colon + 1)..], axisOrderOfTheCrs: false) : null;
    }

    private static WcsCrs? FromAuthority(string authority, string code, bool axisOrderOfTheCrs)
    {
        // CRS84 by its OGC name (OGC:CRS84) and by the old CRS:84; QGIS writes the latter as urn:ogc:def:crs:CRS::84
        if ((authority.Equals("OGC", StringComparison.OrdinalIgnoreCase) && code.Equals("CRS84", StringComparison.OrdinalIgnoreCase))
            || (authority.Equals("CRS", StringComparison.OrdinalIgnoreCase) && code == "84"))
            return Crs84;
        if (!authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase)) return null;
        return code switch
        {
            "4326" => axisOrderOfTheCrs ? Epsg4326 : Crs84,
            "3857" or "900913" or "3785" => WebMercator,
            _ => null
        };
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
    public double[] Project(double[] eastNorth, WcsCrs target)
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
