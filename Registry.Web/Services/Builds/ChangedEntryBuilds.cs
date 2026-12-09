using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Builds;

/// <summary>
/// The builds of the entries an index write changed besides its own (libddb's <c>changed</c> of
/// <see cref="BatchAddResult.Changed"/>): a model or a splat indexed before its georeference sidecar (an ODM
/// <c>coords.txt</c>, uploaded with its folder several files at a time) is georeferenced when the sidecar arrives, and
/// its build is then named by that georeference, under which nothing is built. Each changed entry that is buildable
/// and not built is queued (<see cref="BuildScheduler.QueueUnbuiltAsync"/>), unless a file of the write builds it (the
/// drawing of a .prj is built by the build of the .prj, which the write queues). The entries have changed already:
/// a failure is logged, never thrown.
/// </summary>
public sealed class ChangedEntryBuilds
{
    private readonly BuildScheduler _builds;
    private readonly IBuildArtifactResolver _artifacts;
    private readonly RegistryContext _db;
    private readonly ILogger<ChangedEntryBuilds> _logger;

    public ChangedEntryBuilds(BuildScheduler builds, IBuildArtifactResolver artifacts, RegistryContext db,
        ILogger<ChangedEntryBuilds> logger)
    {
        _builds = builds;
        _artifacts = artifacts;
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// Queues the builds of <paramref name="changed"/>, the entries of the dataset <paramref name="dataset"/> (index
    /// <paramref name="ddb"/>) a write of <paramref name="written"/> changed.
    /// </summary>
    /// <returns>The builds queued (none when nothing was due or they could not be queued).</returns>
    public async Task<IReadOnlyList<QueuedBuild>> QueueAsync(DatasetKey dataset, IDDB ddb,
        IReadOnlyCollection<string> written, IReadOnlyCollection<string> changed)
    {
        if (changed.Count == 0)
            return [];

        return await BestEffort.GetAsync<IReadOnlyList<QueuedBuild>>(async () =>
        {
            var dsSlug = await _db.Datasets.AsNoTracking().Where(d => d.InternalRef == dataset.InternalRef)
                .Select(d => d.Slug).FirstOrDefaultAsync();
            if (dsSlug == null)
                return [];

            // The entries a file of the write builds as its sidecar (its build is theirs)
            var builtByWrite = written.Count == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : _artifacts.GetBuilds(ddb, [.. written])
                    .Where(b => b.Build?.Source is { } source && !string.Equals(source, b.Path, StringComparison.Ordinal))
                    .Select(b => b.Build!.Source!)
                    .ToHashSet(StringComparer.Ordinal);
            var due = changed.Where(p => !builtByWrite.Contains(p)).Distinct(StringComparer.Ordinal).ToArray();
            if (due.Length == 0)
                return [];

            var queued = await _builds.QueueUnbuiltAsync(new BuildTarget(ddb, dataset, dataset.OrgSlug, dsSlug), due);
            if (queued.Count > 0)
                _logger.LogInformation("Queued {Count} build(s) of entries changed by an index write in {OrgSlug}/{DsSlug}",
                    queued.Count, dataset.OrgSlug, dsSlug);
            return queued;
        }, ex =>
        {
            _logger.LogWarning(ex, "Cannot queue the builds of {Count} entries an index write changed in {OrgSlug}/{InternalRef}",
                changed.Count, dataset.OrgSlug, dataset.InternalRef);
            return [];
        });
    }
}
