using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// The files and folders a request selects (<c>paths</c>) and those it leaves out of them (<c>exclude</c>), normalized,
/// deduplicated and sorted; "" is the root of the dataset. For each file the nearest listed ancestor, or the file itself,
/// decides. Paths match whole segments and letter case.
/// </summary>
public sealed class PhotogrammetrySelection
{
    private readonly HashSet<string> _paths;
    private readonly HashSet<string> _exclude;

    private PhotogrammetrySelection(IReadOnlyList<string> paths, IReadOnlyList<string> exclude)
    {
        Paths = paths;
        Exclude = exclude;
        _paths = paths.ToHashSet(StringComparer.Ordinal);
        _exclude = exclude.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The selected files and folders.</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary>The files and folders left out.</summary>
    public IReadOnlyList<string> Exclude { get; }

    /// <summary>The selection of <paramref name="paths"/> without <paramref name="exclude"/> (null: nothing left out).</summary>
    /// <exception cref="ArgumentException">No path is selected, an item is not a text, or a path is in both lists.</exception>
    /// <exception cref="Registry.Web.Exceptions.InvalidDatasetPathException">A path breaks the rule of dataset paths.</exception>
    public static PhotogrammetrySelection Of(DatasetPathPolicy policy, IReadOnlyList<string?>? paths,
        IReadOnlyList<string?>? exclude)
    {
        if (paths is not { Count: > 0 })
            throw new ArgumentException("'paths' must name at least one file or folder.");

        var selected = Normalize(policy, "paths", paths);
        var left = exclude == null ? [] : Normalize(policy, "exclude", exclude);

        if (selected.Intersect(left, StringComparer.Ordinal).FirstOrDefault() is { } both)
            throw new ArgumentException($"A path cannot be both in 'paths' and in 'exclude': '{both}'.");

        return new PhotogrammetrySelection(selected, left);
    }

    /// <summary>The selection of the raw parameters of a task (null: the parameter is absent).</summary>
    /// <returns>The selection, or null when the parameters have neither.</returns>
    /// <exception cref="ArgumentException">A value is not an array of texts, <c>exclude</c> comes without <c>paths</c>, or
    /// the lists are refused by <see cref="Of"/>.</exception>
    public static PhotogrammetrySelection? Parse(DatasetPathPolicy policy, JsonElement? paths, JsonElement? exclude)
    {
        if (paths is not { } selected)
            return exclude == null ? null : throw new ArgumentException("'exclude' needs 'paths'.");

        return Of(policy, Texts("paths", selected), exclude is { } left ? Texts("exclude", left) : null);
    }

    /// <summary>The same selected paths without <paramref name="exclude"/>, normalized paths.</summary>
    public PhotogrammetrySelection Without(IEnumerable<string> exclude) =>
        new(Paths, Sorted(exclude));

    /// <summary>Whether <paramref name="path"/> is listed in <c>paths</c> itself.</summary>
    public bool IsListed(string path) => _paths.Contains(path);

    /// <summary>Whether a folder above <paramref name="path"/> is listed in <c>paths</c>.</summary>
    public bool IsInsideListed(string path)
    {
        while (path.Length > 0)
        {
            path = PhotogrammetryListing.ParentOf(path);
            if (_paths.Contains(path))
                return true;
        }

        return false;
    }

    /// <summary>Whether <paramref name="path"/> is selected: listed, or inside a listed folder (left out or not).</summary>
    public bool Covers(string path) => IsListed(path) || IsInsideListed(path);

    /// <summary>Whether <paramref name="path"/> is sent: its nearest listed ancestor, or itself, is in <c>paths</c>.</summary>
    public bool Sends(string path)
    {
        while (true)
        {
            if (_paths.Contains(path))
                return true;
            if (path.Length == 0 || _exclude.Contains(path))
                return false;
            path = PhotogrammetryListing.ParentOf(path);
        }
    }

    private static List<string?> Texts(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array ||
            value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ArgumentException($"'{name}' must be a list of paths.");

        return [.. value.EnumerateArray().Select(item => item.GetString())];
    }

    private static IReadOnlyList<string> Normalize(DatasetPathPolicy policy, string name, IReadOnlyList<string?> raw) =>
        Sorted(raw.Select(path => path switch
        {
            null => throw new ArgumentException($"'{name}' must be a list of paths."),
            // Only these name the root: a blank text is refused, never read as the whole dataset
            "" or "/" => string.Empty,
            _ => policy.NormalizeRequestPath(path)
        }));

    private static IReadOnlyList<string> Sorted(IEnumerable<string> paths) =>
        [.. paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
