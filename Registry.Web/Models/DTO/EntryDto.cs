using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Registry.Ports.Json;
using Registry.Ports;
using Registry.Ports.DroneDB;

namespace Registry.Web.Models.DTO;

public class EntryDto
{
    // Every entry has a path: DroneDB writes it in each entry it lists (a Registry answers it as such), and the code
    // that builds an entry sets it
    [JsonPropertyName("path")]
    public string Path { get; set; } = null!;

    [JsonPropertyName("hash")]
    public string? Hash { get; set; }

    [JsonPropertyName("type")]
    public EntryType Type { get; set; }

    [JsonPropertyName("properties")]
    [JsonConverter(typeof(SharedDocumentMapConverter))]
    public Dictionary<string, JsonElement>? Properties { get; set; }

    [JsonPropertyName("mtime")]
    [JsonConverter(typeof(SecondEpochConverter))]
    public DateTime ModifiedTime { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("depth")]
    public int Depth { get; set; }

    [JsonPropertyName("point_geom")]
    public JsonElement? PointGeometry { get; set; }

    [JsonPropertyName("polygon_geom")]
    public JsonElement? PolygonGeometry { get; set; }

    /// <summary>
    /// Build status of this entry: "queued" (a build task of it waits for its turn), "building" (a worker runs a
    /// build task of it), "pending" (build deferred, see <see cref="BuildMissingDependencies"/>), "failed" (no task
    /// left and the last build failed), or "notBuilt" (buildable and not built, and no build task of it: nothing builds
    /// it until somebody asks). A build task of the entry is one queued for its path or for a companion file whose build
    /// is its build (the upload of a .dbf queues the build that builds its .shp). Null when the entry is not buildable,
    /// is a companion file (its build is its main file's), or its build is already complete ("ready" is the default
    /// state and is not transmitted).
    /// </summary>
    [JsonPropertyName("buildStatus")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BuildStatus { get; set; }

    /// <summary>
    /// Names of the dependencies (companion/sidecar files or external tools)
    /// still missing, blocking the build. Only set when
    /// <see cref="BuildStatus"/> is "pending".
    /// </summary>
    [JsonPropertyName("buildMissingDependencies")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? BuildMissingDependencies { get; set; }

    /// <summary>
    /// The pending build waits for files the dataset lacks (<see cref="BuildMissingDependencies"/>): it runs
    /// when one of them is added, not on a timer. As libddb reports it; only set when <see cref="BuildStatus"/>
    /// is "pending".
    /// </summary>
    [JsonPropertyName("buildAwaitingFiles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BuildAwaitingFiles { get; set; }

    /// <summary>
    /// The artifacts of the entry's own build that exist (libddb's build manifest), absent when there are
    /// none: a client reads them instead of composing build paths or probing files.
    /// </summary>
    [JsonPropertyName("artifacts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArtifactLinkDto[]? Artifacts { get; set; }
}