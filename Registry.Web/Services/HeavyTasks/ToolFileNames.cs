using System;
using System.IO;
using Registry.Common;
using Registry.Web.Services.Import;

namespace Registry.Web.Services.HeavyTasks;

/// <summary>The file names a tool derives from what the caller sent, for the artifact it produces.</summary>
public static class ToolFileNames
{
    /// <summary>
    /// <paramref name="name"/> as a safe file name: without any directory component (a path traversal or an absolute
    /// path cannot leave the task's work folder), with the characters no file name may have replaced, a Windows
    /// device name escaped and the length capped (<see cref="FileImportPolicy.SanitizePathSegments"/>), so the name
    /// is one every file system and browser takes; <paramref name="fallback"/> when nothing usable is left.
    /// </summary>
    public static string Safe(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var safe = FileImportPolicy.SanitizePathSegments(Path.GetFileName(name.Trim().ToDdbPath()));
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
        return IsUsable(Path.GetFileNameWithoutExtension(safe)) ? safe : fallback;
    }

    /// <summary>A name that is more than dots, spaces and underscores (what is left of a name made only of others).</summary>
    private static bool IsUsable(string name) => name.Trim('.', ' ', '_').Length > 0;
}
