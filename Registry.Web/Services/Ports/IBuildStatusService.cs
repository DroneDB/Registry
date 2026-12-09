using System.Collections.Generic;
using System.Threading.Tasks;
using Registry.Ports.DroneDB;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Ports;

/// <summary>
/// Computes and annotates the build status (building/queued/pending/failed/notBuilt) of
/// buildable entries, surfacing why a build has not completed yet. Built
/// (ready) and non-buildable entries are left untouched (no status assigned):
/// "built" is the default state and is not transmitted to clients.
/// </summary>
public interface IBuildStatusService
{
    /// <summary>
    /// Annotates <see cref="EntryDto.BuildStatus"/> (and, for pending builds,
    /// <see cref="EntryDto.BuildMissingDependencies"/> and <see cref="EntryDto.BuildAwaitingFiles"/>) on every buildable
    /// entry in <paramref name="entries"/>, and <see cref="EntryDto.Artifacts"/> on every entry whose own
    /// build has artifacts. Entries that are not buildable, or whose build is already complete, are left with
    /// a null status.
    /// </summary>
    /// <param name="orgSlug">Organization slug.</param>
    /// <param name="dsSlug">Dataset slug.</param>
    /// <param name="ddb">Opened DDB instance for the dataset.</param>
    /// <param name="entries">Entries to annotate in place.</param>
    Task AnnotateAsync(string orgSlug, string dsSlug, IDDB ddb, IReadOnlyList<EntryDto> entries);

    /// <summary>
    /// The build status <see cref="AnnotateAsync"/> gives the entry <paramref name="path"/> of type
    /// <paramref name="type"/> (one of <see cref="EntryBuildStatuses"/>), or null when it has none.
    /// </summary>
    Task<string?> GetStatusAsync(string orgSlug, string dsSlug, IDDB ddb, string path, EntryType type);
}

/// <summary>
/// The values of <see cref="EntryDto.BuildStatus"/>. A build task of an entry is a build task queued for its path or for
/// another file whose build is the entry's build: the build of a companion file (the .dbf, .shx or .prj of a shapefile)
/// is the build of its main file, and the main file is "queued", then "building", while it runs. A companion file has no
/// status of its own: its build, its artifacts and its Build action are those of its main file.
/// </summary>
public static class EntryBuildStatuses
{
    /// <summary>A build task of the entry waits for its turn (not started by a worker yet).</summary>
    public const string Queued = "queued";

    /// <summary>A worker runs a build task of the entry.</summary>
    public const string Building = "building";

    /// <summary>libddb deferred the build: it waits for files, or for a retry after a temporary error.</summary>
    public const string Pending = "pending";

    /// <summary>No build task of the entry is unfinished and the last one failed.</summary>
    public const string Failed = "failed";

    /// <summary>
    /// The entry is buildable and not built, and no build task of it is unfinished: nothing builds it until somebody
    /// does (a build, a rescan, or the nightly check).
    /// </summary>
    public const string NotBuilt = "notBuilt";
}
