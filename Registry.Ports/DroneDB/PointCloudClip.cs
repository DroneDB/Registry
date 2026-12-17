using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Registry.Ports.DroneDB;

/// <summary>Which side of the clip volumes a clip keeps (the <c>keep</c> option of <c>DDBClipPointCloud</c>).</summary>
public static class ClipKeep
{
    /// <summary>The points that match the volumes.</summary>
    public const string Inside = "inside";

    /// <summary>The points that do not match the volumes.</summary>
    public const string Outside = "outside";

    /// <summary>Every value, in the order a message names them.</summary>
    public static readonly IReadOnlyList<string> Values = [Inside, Outside];
}

/// <summary>How a point matches several boxes (the <c>match</c> option of <c>DDBClipPointCloud</c>).</summary>
public static class ClipMatch
{
    /// <summary>A point matches when it is in at least one box.</summary>
    public const string Any = "any";

    /// <summary>A point matches when it is in every box.</summary>
    public const string All = "all";

    /// <summary>Every value, in the order a message names them.</summary>
    public static readonly IReadOnlyList<string> Values = [Any, All];
}

/// <summary>
/// One clip volume, an oriented box in the coordinates of the COPC of the point cloud: its centre and its three edges as
/// vectors with their full length. A point is inside when, for each edge <c>a</c>, <c>|(p - centre) . a| &lt;= |a|^2 / 2</c>.
/// </summary>
/// <param name="Center">The centre, three numbers.</param>
/// <param name="Axes">The three edge vectors, three numbers each.</param>
public sealed record ClipBox(IReadOnlyList<double> Center, IReadOnlyList<IReadOnlyList<double>> Axes);

/// <summary>What <c>DDBClipPointCloud</c> writes (<see cref="Keep"/>, <see cref="Match"/> and the <see cref="Boxes"/> decide which points).</summary>
/// <param name="Keep">A <see cref="ClipKeep"/> value.</param>
/// <param name="Match">A <see cref="ClipMatch"/> value.</param>
/// <param name="Boxes">The clip volumes, at least one.</param>
/// <param name="Overwrite">Replace an output that exists (in one rename, once the clip is complete); without it libddb refuses it.</param>
/// <param name="MaxBytes">Stop, and leave no file, when the clip file would be larger than this many bytes; null for no limit.</param>
public sealed record PointCloudClipOptions(string Keep, string Match, IReadOnlyList<ClipBox> Boxes,
    bool Overwrite = false, long? MaxBytes = null);

/// <summary>The output of <c>DDBClipPointCloud</c>: <c>{"points", "sourcePoints", "bytes"}</c>.</summary>
public sealed class PointCloudClipResult
{
    /// <summary>The points written to the clip file.</summary>
    [JsonPropertyName("points")]
    public long Points { get; set; }

    /// <summary>The points of the point cloud, all read.</summary>
    [JsonPropertyName("sourcePoints")]
    public long SourcePoints { get; set; }

    /// <summary>The size of the clip file.</summary>
    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }
}
