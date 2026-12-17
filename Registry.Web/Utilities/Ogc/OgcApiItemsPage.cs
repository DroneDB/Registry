using System;
using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// A page of the items of a collection of OGC API – Features (OGC 17-069r4 §7.15.4 to §7.15.8): the GeoJSON feature
/// collection DroneDB writes for the page, with the members a client pages by, <c>numberMatched</c> (the features the
/// request selects), <c>numberReturned</c> (those on the page) and <c>links</c> (<c>self</c>, <c>next</c> while
/// features are left, <c>prev</c> after the first page). The features are not parsed again: the members are written
/// in front of DroneDB's, whose features are only counted.
/// </summary>
public static class OgcApiItemsPage
{
    /// <summary>
    /// The page <paramref name="featureCollection"/> (DroneDB's GeoJSON of the page) of the <paramref name="numberMatched"/>
    /// features the request selects, with the link to itself (<paramref name="self"/>) and to the pages around it
    /// (<paramref name="pages"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is not a GeoJSON feature collection.</exception>
    public static string Write(string featureCollection, long numberMatched, string self, OgcPageLinks pages)
    {
        ArgumentNullException.ThrowIfNull(featureCollection);
        ArgumentNullException.ThrowIfNull(pages);
        var open = featureCollection.IndexOf('{', StringComparison.Ordinal);
        if (open < 0 || !string.IsNullOrWhiteSpace(featureCollection[..open]))
            throw new InvalidOperationException("The page of features is not a JSON object");
        var returned = CountFeatures(featureCollection);

        var links = new JsonArray(Link(self, "self", "This page"));
        if (pages.Next != null)
            links.Add(Link(pages.Next, "next", "The next page"));
        if (pages.Previous != null)
            links.Add(Link(pages.Previous, "prev", "The previous page"));

        var members = new JsonObject
        {
            ["numberMatched"] = numberMatched,
            ["numberReturned"] = returned,
            ["links"] = links
        }.ToJsonString();

        // `{"numberMatched":…,"links":[…]}` without its closing brace, then a comma unless DroneDB's object is empty
        var rest = featureCollection[(open + 1)..];
        var empty = rest.TrimStart().StartsWith('}');
        var sb = new StringBuilder(featureCollection.Length + members.Length + 2);
        sb.Append(featureCollection, 0, open).Append(members, 0, members.Length - 1);
        if (!empty)
            sb.Append(',');
        return sb.Append(rest).ToString();
    }

    // A link as the other OGC API links are written (OgcApiLinkDto)
    private static JsonObject Link(string href, string rel, string title) => new()
    {
        ["href"] = href,
        ["rel"] = rel,
        ["type"] = OgcApiFeaturesConformance.GeoJsonMediaType,
        ["title"] = title
    };

    // The number of elements of the top-level "features" array, read without building them
    private static int CountFeatures(string featureCollection)
    {
        var length = Encoding.UTF8.GetMaxByteCount(featureCollection.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var written = Encoding.UTF8.GetBytes(featureCollection, buffer);
            var reader = new Utf8JsonReader(buffer.AsSpan(0, written));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidOperationException("The page of features is not a JSON object");
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isFeatures = reader.ValueTextEquals("features"u8);
                reader.Read();
                if (isFeatures && reader.TokenType == JsonTokenType.StartArray)
                {
                    var count = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        reader.Skip();
                        count++;
                    }
                    return count;
                }
                reader.Skip();
            }
            throw new InvalidOperationException("The page of features has no features array");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The page of features is not valid JSON", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
