using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Hosting;

/// <summary>
/// Warns at start when <c>StoragePath</c> is in a container's own filesystem. The Registry keeps there what must
/// outlive a container: the instance id, the record of the upgrade rescans, the update-check state, the saved e-mail
/// templates, the logos of the organizations and the branding files it serves. A deployment that mounts the
/// subfolders of the storage folder (datasets, cache, logs, temp) instead of the whole folder leaves
/// <c>StoragePath</c> (<c>./data</c>, so <c>/data/data</c>) in the container's layer: a recreated container starts with none of it, runs the upgrade
/// rescan of every dataset again and has a new instance id, with nothing in the log. Linux only, where
/// <c>/proc/self/mountinfo</c> says which filesystem holds the path; it never stops the start.
/// </summary>
internal sealed class StoragePathMountCheck : IStartupTask
{
    private const string MountInfoPath = "/proc/self/mountinfo";

    /// <summary>The filesystems a container engine gives a container's own root.</summary>
    private static readonly HashSet<string> ContainerLayerFilesystems =
        new(StringComparer.Ordinal) { "overlay", "aufs", "fuse-overlayfs" };

    private readonly IOptions<StorageOptions> _storage;
    private readonly IFileSystem _fs;
    private readonly ILogger<StoragePathMountCheck> _logger;

    public StoragePathMountCheck(IOptions<StorageOptions> storage, IFileSystem fs, ILogger<StoragePathMountCheck> logger)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public int Order => StartupTaskOrder.StorageMounts;

    public Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
            return Task.CompletedTask;

        string mountInfo;
        try
        {
            mountInfo = _fs.ReadAllText(MountInfoPath);
        }
        catch (IOException)
        {
            return Task.CompletedTask;
        }
        catch (UnauthorizedAccessException)
        {
            return Task.CompletedTask;
        }

        var path = Path.GetFullPath(_storage.Value.StoragePath ?? ".");
        if (IsInContainerLayer(path, mountInfo))
            _logger.LogWarning(
                "StoragePath {StoragePath} is in the container's own filesystem: the instance id, the record of the " +
                "upgrade rescans, the update-check state, the saved e-mail templates, the organization logos and the " +
                "branding files kept there are lost when the container is recreated, and the next start rescans " +
                "every dataset again. Mount a volume at {StoragePath} or at a folder above it", path, path);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether <paramref name="path"/> (absolute) is held by the root mount of a container: no mount of
    /// <paramref name="mountInfo"/> (the text of <c>/proc/self/mountinfo</c>) is closer to it than <c>/</c>, and
    /// <c>/</c> is an overlay filesystem.
    /// </summary>
    internal static bool IsInContainerLayer(string path, string mountInfo)
    {
        var holder = MountOf(path, Parse(mountInfo));
        return holder is { MountPoint: "/" } && ContainerLayerFilesystems.Contains(holder.Value.FileSystem);
    }

    /// <summary>The mount that holds <paramref name="path"/>: the one with the longest mount point above it.</summary>
    internal static (string MountPoint, string FileSystem)? MountOf(string path,
        IEnumerable<(string MountPoint, string FileSystem)> mounts) =>
        mounts.Where(m => Holds(m.MountPoint, path))
            .OrderByDescending(m => m.MountPoint.Length)
            .Cast<(string, string)?>()
            .FirstOrDefault();

    private static bool Holds(string mountPoint, string path) =>
        mountPoint == "/" ||
        path == mountPoint ||
        path.StartsWith(mountPoint + "/", StringComparison.Ordinal);

    /// <summary>
    /// The mount point (field 5) and filesystem type (the first field after the "-" separator) of each line of
    /// <c>/proc/self/mountinfo</c>. A later mount on the same point hides an earlier one, so the last line wins.
    /// </summary>
    internal static IEnumerable<(string MountPoint, string FileSystem)> Parse(string mountInfo)
    {
        var byPoint = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in mountInfo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ');
            var separator = Array.IndexOf(fields, "-");
            if (fields.Length < 5 || separator < 6 || separator + 1 >= fields.Length)
                continue;
            byPoint[Unescape(fields[4])] = fields[separator + 1];
        }

        return byPoint.Select(p => (p.Key, p.Value));
    }

    /// <summary>The kernel writes a space, a tab, a newline and a backslash of a path as three octal digits.</summary>
    private static string Unescape(string field)
    {
        if (!field.Contains('\\'))
            return field;

        var text = new StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && IsOctal(field, i + 1))
            {
                text.Append((char)Convert.ToInt32(field.Substring(i + 1, 3), 8));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }

        return text.ToString();
    }

    private static bool IsOctal(string text, int start) =>
        start + 3 <= text.Length && text.Substring(start, 3).All(c => c is >= '0' and <= '7');
}
