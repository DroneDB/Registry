using System;
using System.Threading;

namespace Registry.Ports.DroneDB;

/// <summary>
/// What a point cloud gives to other tools: the clip of its points to a LAZ file. It reads the whole COPC, so a host
/// calls it from a heavy task.
/// </summary>
public interface IDdbPointCloud
{
    /// <summary>
    /// Writes the points of the point cloud <paramref name="entryPath"/> that the clip volumes select to the LAZ file
    /// <paramref name="outputPath"/> (<c>DDBClipPointCloud</c>), from its built COPC: every level of detail, every field of
    /// every point unchanged. The file appears only when it is complete: a failed or canceled call leaves no file, and an
    /// output that is replaced stays as it was. Only reads the dataset and takes no build lock.
    /// </summary>
    /// <param name="outputPath">An absolute path of the filesystem.</param>
    /// <param name="options">The volumes, the side to keep, the replace flag and the size limit.</param>
    /// <param name="progress">Receives the fraction of the points read and the phase (<c>clipping</c>).</param>
    /// <param name="cancellationToken">Stops the call at its next node (<see cref="DdbCanceledException"/>).</param>
    /// <exception cref="DdbInvalidArgumentsException">The entry is not a point cloud; no point matches, or every point
    /// matches ("No point of the cloud matches the clip volumes."); the output exists without
    /// <see cref="PointCloudClipOptions.Overwrite"/>; or the clip file is larger than
    /// <see cref="PointCloudClipOptions.MaxBytes"/> (<see cref="DdbInvalidArgumentsException.Reason"/>
    /// <see cref="DdbInvalidArgumentsException.Reasons.OutputTooLarge"/>).</exception>
    /// <exception cref="DdbNotFoundException">The entry is not in the dataset or its point cloud is not built.</exception>
    /// <exception cref="DdbRetryableException">The disk is (nearly) full.</exception>
    PointCloudClipResult ClipPointCloud(string entryPath, string outputPath, PointCloudClipOptions options,
        Action<double, string?>? progress, CancellationToken cancellationToken);
}
