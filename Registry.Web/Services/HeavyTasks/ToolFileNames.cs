using System;
using Registry.Web.Services.Import;

namespace Registry.Web.Services.HeavyTasks;

/// <summary>The file names a tool derives from what the caller sent, for the artifact it produces.</summary>
public static class ToolFileNames
{
    /// <summary>
    /// <paramref name="name"/> as a safe file name: without any directory component (a path traversal or an absolute
    /// path cannot leave the task's work folder), with the characters no file name may have replaced, a Windows
    /// device name escaped and the length capped (<see cref="FileImportPolicy.SanitizePathSegments"/>), so the name
    /// is one every file system and browser takes; <paramref name="fallback"/> when nothing usable is left. The same
    /// name on every OS: "a:b.zip" is "a_b.zip" on Windows too, where the file-name helpers of the framework read
    /// "a:" as a drive (<see cref="FileImportPolicy.LastSegment"/>).
    /// </summary>
    public static string Safe(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var safe = FileImportPolicy.SanitizePathSegments(FileImportPolicy.LastSegment(name.Trim()));
        return IsUsable(safe) ? safe : fallback;
    }

    /// <summary>
    /// <see cref="Safe(string?, string)"/> of a name that ends in <paramref name="extension"/> (".zip"): added when the
    /// caller left it out, before the length cap, which keeps it; <paramref name="fallback"/> when the name is the
    /// extension alone.
    /// </summary>
    public static string Safe(string? name, string fallback, string extension)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var trimmed = name.Trim();
        var safe = Safe(trimmed.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + extension,
            fallback);
        return IsUsable(FileImportPolicy.LastSegmentStem(safe)) ? safe : fallback;
    }

    /// <summary>
    /// The name of the entry at the dataset path <paramref name="path"/> (its last segment), the same on every OS;
    /// empty for no path.
    /// </summary>
    public static string EntryName(string? path) => path is null ? string.Empty : FileImportPolicy.LastSegment(path);

    /// <summary><see cref="EntryName"/> without its extension.</summary>
    public static string EntryStem(string? path) => path is null ? string.Empty : FileImportPolicy.LastSegmentStem(path);

    /// <summary>A name that is more than dots, spaces and underscores (what is left of a name made only of others).</summary>
    private static bool IsUsable(string name) => name.Trim('.', ' ', '_').Length > 0;
}
