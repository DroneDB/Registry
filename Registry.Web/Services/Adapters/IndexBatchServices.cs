using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// What a batch of the <see cref="DatasetIndexQueue"/> uses in its scope: the datasets it writes, and the builds of
/// the entries a write changed besides its own (<see cref="ChangedEntryBuilds"/>; none on a host without build
/// scheduling).
/// </summary>
public sealed class IndexBatchServices
{
    private readonly ChangedEntryBuilds? _changedBuilds;
    private readonly ILogger<IndexBatchServices> _logger;

    public IndexBatchServices(IDdbManager datasets, ILogger<IndexBatchServices> logger,
        ChangedEntryBuilds? changedBuilds = null)
    {
        Datasets = datasets;
        _logger = logger;
        _changedBuilds = changedBuilds;
    }

    /// <summary>The datasets the batch writes.</summary>
    public IDdbManager Datasets { get; }

    /// <summary>
    /// The batch wrote <paramref name="result"/> to <paramref name="dataset"/>: the entries it changed besides its own
    /// (libddb's <see cref="BatchAddResult.Changed"/>: a model its coords.txt georeferenced) are built under their new
    /// build key. The index is written and the callers of the batch told: a failure is logged, never theirs.
    /// </summary>
    public async Task ChangedAsync(DatasetKey dataset, BatchAddResult result)
    {
        if (result.Changed.Count == 0)
            return;
        if (_changedBuilds == null)
        {
            _logger.LogWarning("No build scheduling to build the {Count} entries an index write changed in {Org}/{Ref}",
                result.Changed.Count, dataset.OrgSlug, dataset.InternalRef);
            return;
        }

        await BestEffort.RunAsync(
            () => _changedBuilds.QueueAsync(dataset, Datasets.Get(dataset.OrgSlug, dataset.InternalRef),
                [.. result.Entries.Select(e => e.Path)], [.. result.Changed.Select(e => e.Path)]),
            ex => _logger.LogWarning(ex, "Cannot build the {Count} entries an index write changed in {Org}/{Ref}",
                result.Changed.Count, dataset.OrgSlug, dataset.InternalRef));
    }
}
