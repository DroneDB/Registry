using System;
using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The answer of a WMS GetFeatureInfo in the format the client asks (INFO_FORMAT). libddb answers the query of a raster
/// at a point in JSON: <c>{"lon", "lat", "pixel": [x, y], "bands": [{"value", "nodata"?}]}</c>, the value null where the
/// band has no data or the point is outside the raster. A JSON or text format gets it as it is. An XML format
/// (<c>text/xml</c>, <c>application/xml</c>) gets the same facts as one GML feature, the form GIS clients read as the
/// features of the point (QGIS shows its fields in the Identify panel; a document of another form is no feature to it):
/// <code>
/// &lt;wfs:FeatureCollection xmlns:wfs="http://www.opengis.net/wfs" xmlns:gml="http://www.opengis.net/gml" xmlns:ddb="..."&gt;
///   &lt;gml:featureMember&gt;
///     &lt;ddb:pixel&gt;
///       &lt;ddb:layer&gt;ortho.tif&lt;/ddb:layer&gt;
///       &lt;ddb:lon&gt;-91.994&lt;/ddb:lon&gt;&lt;ddb:lat&gt;46.8425&lt;/ddb:lat&gt;
///       &lt;ddb:pixelX&gt;2360&lt;/ddb:pixelX&gt;&lt;ddb:pixelY&gt;2186&lt;/ddb:pixelY&gt;
///       &lt;ddb:band_1&gt;115&lt;/ddb:band_1&gt;&lt;ddb:band_2&gt;133&lt;/ddb:band_2&gt;
///     &lt;/ddb:pixel&gt;
///   &lt;/gml:featureMember&gt;
/// &lt;/wfs:FeatureCollection&gt;
/// </code>
/// A band with no data at the point has no <c>band_N</c> element. Numbers are written with a decimal point, whatever
/// the culture of the server.
/// </summary>
public static class WmsFeatureInfo
{
    // GML 2 and WFS 1.0, the feature collection of a GetFeatureInfo that clients parse
    private const string NsWfs10 = "http://www.opengis.net/wfs";
    private const string NsGml2 = "http://www.opengis.net/gml";

    /// <summary>Whether <paramref name="infoFormat"/> is answered as XML.</summary>
    public static bool IsXml(string infoFormat) =>
        infoFormat.Contains("xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>The answer in <paramref name="infoFormat"/> for libddb's <paramref name="json"/> of <paramref name="layer"/>.</summary>
    public static string Format(string json, string layer, string infoFormat) =>
        IsXml(infoFormat) ? ToXml(json, layer) : json;

    /// <summary>The XML of libddb's <paramref name="json"/> for the raster <paramref name="layer"/>.</summary>
    public static string ToXml(string json, string layer)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        using var text = new Utf8StringWriter();
        using (var w = XmlWriter.Create(text, new XmlWriterSettings { Indent = false }))
        {
            w.WriteStartDocument();
            w.WriteStartElement("wfs", "FeatureCollection", NsWfs10);
            w.WriteAttributeString("xmlns", "gml", null, NsGml2);
            w.WriteAttributeString("xmlns", "ddb", null, OgcNamespaces.Ddb);
            w.WriteStartElement("gml", "featureMember", NsGml2);
            w.WriteStartElement("ddb", "pixel", OgcNamespaces.Ddb);
            w.WriteElementString("ddb", "layer", OgcNamespaces.Ddb, layer);
            WriteNumber(w, "lon", Property(root, "lon"));
            WriteNumber(w, "lat", Property(root, "lat"));
            if (Property(root, "pixel") is { ValueKind: JsonValueKind.Array } pixel && pixel.GetArrayLength() == 2)
            {
                WriteNumber(w, "pixelX", pixel[0]);
                WriteNumber(w, "pixelY", pixel[1]);
            }

            if (Property(root, "bands") is { ValueKind: JsonValueKind.Array } bands)
            {
                var number = 1;
                foreach (var band in bands.EnumerateArray())
                    WriteNumber(w, "band_" + (number++).ToString(CultureInfo.InvariantCulture), Property(band, "value"));
            }

            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }

        return text.ToString();
    }

    private static JsonElement? Property(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) ? value : null;

    // The element of a number; nothing for a missing or null value
    private static void WriteNumber(XmlWriter w, string element, JsonElement? value)
    {
        if (value is { ValueKind: JsonValueKind.Number } number)
            w.WriteElementString("ddb", element, OgcNamespaces.Ddb,
                number.GetDouble().ToString("R", CultureInfo.InvariantCulture));
    }
}
