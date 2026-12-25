using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Registry.Common;

namespace Registry.Web.HealthChecks;

public class DiskSpaceHealthCheck : IHealthCheck
{
    private readonly string? _path;
    private readonly float _freeSpacePercWarningThreshold;

    public const float DefaultFreeSpacePercWarningThreshold = 0.1f;

    public DiskSpaceHealthCheck(string? path, float freeSpacePercWarningThreshold = DefaultFreeSpacePercWarningThreshold)
    {
        _path = path;
        _freeSpacePercWarningThreshold = freeSpacePercWarningThreshold;
    }

    /// <summary>
    /// The space of the volume <paramref name="path"/> is on, or null when it is not found: the one reading of the
    /// storage folders, for the health report and the jobs console alike.
    /// </summary>
    public static VolumeInfo? Volume(string? path) => VolumeInfo.For(path);

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = new CancellationToken())
    {

        // The path's own volume, the one disk-space API
        var volume = Volume(_path);
        float? freePerc = volume is { TotalBytes: > 0 } ? (float)volume.AvailableFreeBytes / volume.TotalBytes : null;

        // The sizes are null when the volume is not found: the health report shows them as null
        IReadOnlyDictionary<string, object> data = new Dictionary<string, object?>
        {
            {"StorageTotalSize", volume?.TotalBytes},
            {"StorageFreeSpace", volume?.AvailableFreeBytes},
            {"StorageFreeSpacePerc", freePerc}
        }!;

        if (freePerc <= _freeSpacePercWarningThreshold)
            return Task.FromResult(HealthCheckResult.Degraded("Low on available disk space", null, data));

        return Task.FromResult(HealthCheckResult.Healthy("Free disk space is fine", data));

    }
}