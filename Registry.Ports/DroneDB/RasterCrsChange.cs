using System.Text.Json.Serialization;

namespace Registry.Ports.DroneDB;

/// <summary>
/// The answer of <c>DDBSetRasterCrs</c>: whether the file was written, and its coordinate system before and after, as
/// libddb reads them from the file itself.
/// </summary>
public class RasterCrsChange
{
    /// <summary>False when the file had the requested coordinate system already: nothing was written.</summary>
    [JsonPropertyName("changed")]
    public bool Changed { get; set; }

    /// <summary>The coordinate system of the file before the call.</summary>
    [JsonPropertyName("previous")]
    public RasterCrsInfo Previous { get; set; } = new();

    /// <summary>The coordinate system of the file after the call, read back from the file.</summary>
    [JsonPropertyName("current")]
    public RasterCrsInfo Current { get; set; } = new();
}

/// <summary>A coordinate system as libddb describes it in the answer of <c>DDBSetRasterCrs</c>.</summary>
public class RasterCrsInfo
{
    /// <summary><c>none</c>, <c>local</c>, <c>projected</c>, <c>geographic</c> or <c>geocentric</c>; a compound system has the kind of its horizontal part.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "none";

    /// <summary>The name of the coordinate system, or null when it has none.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The EPSG code, or null when the system has none.</summary>
    [JsonPropertyName("epsg")]
    public int? Epsg { get; set; }

    /// <summary>The definition as WKT, or null for no coordinate system.</summary>
    [JsonPropertyName("wkt")]
    public string? Wkt { get; set; }
}
