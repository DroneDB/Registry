using System.Collections.Generic;
using System.Linq;
using Registry.Web.HealthChecks;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.JobsConsole;

/// <summary>The space of the folders a host keeps data in.</summary>
internal static class StorageDisks
{
    /// <summary>Measured as the health report measures them; a volume that can not be measured is left out.</summary>
    public static IReadOnlyList<JobHostDiskDto> Of(StorageOptions storage) =>
    [
        .. new (string Name, string? Path)[]
            {
                ("datasets", storage.DatasetsPath), ("cache", storage.CachePath), ("temp", storage.TempPath),
                ("storage", storage.StoragePath)
            }
            .Select(folder => (folder.Name, Volume: DiskSpaceHealthCheck.Volume(folder.Path)))
            .Where(folder => folder.Volume != null)
            .Select(folder => new JobHostDiskDto(folder.Name, folder.Volume!.AvailableFreeBytes,
                folder.Volume.TotalBytes))
    ];
}
