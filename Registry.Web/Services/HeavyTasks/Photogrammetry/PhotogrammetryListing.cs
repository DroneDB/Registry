using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Ports.DroneDB;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// The index of a dataset as a tree, from one listing: its files, its folders and its nested datasets. Folders and nested
/// datasets are never files of a source, and nothing inside a nested dataset is part of this one.
/// </summary>
public sealed class PhotogrammetryListing
{
    private readonly Dictionary<string, EntrySummary> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal) { string.Empty };

    public PhotogrammetryListing(IEnumerable<EntrySummary> entries)
    {
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var listed = entries.ToList();
        var datasets = listed.Where(e => e.Type == EntryType.DroneDB).Select(e => e.Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var entry in listed)
        {
            // The index may hold what is inside a nested dataset: it belongs to that dataset
            if (IsInside(entry.Path, datasets))
                continue;

            _entries[entry.Path] = entry;
            if (entry.Type == EntryType.Directory)
                _folders.Add(entry.Path);

            // Up to the first folder already linked to its parent
            for (var path = entry.Path; path.Length > 0 && linked.Add(path); path = ParentOf(path))
            {
                var parent = ParentOf(path);
                _folders.Add(parent);
                if (!_children.TryGetValue(parent, out var siblings))
                    _children[parent] = siblings = [];
                siblings.Add(path);
            }
        }

        Files = [.. _entries.Values.Where(IsFile).OrderBy(e => e.Path, StringComparer.Ordinal)];
    }

    /// <summary>The listing of the whole index of <paramref name="ddb"/>.</summary>
    public static PhotogrammetryListing Read(IDDB ddb) => new(ddb.FindSummaries(EntryQuery.All));

    /// <summary>Every file of the dataset, sorted by path.</summary>
    public IReadOnlyList<EntrySummary> Files { get; }

    /// <summary>Every folder of the dataset but the root.</summary>
    public IEnumerable<string> Folders => _folders.Where(f => f.Length > 0);

    /// <summary>Whether <paramref name="path"/> is a folder ("" is the root).</summary>
    public bool IsFolder(string path) => _folders.Contains(path);

    /// <summary>Whether <paramref name="path"/> names something of the dataset.</summary>
    public bool Exists(string path) => IsFolder(path) || _entries.ContainsKey(path);

    /// <summary>The entry at <paramref name="path"/>; null for the root and a folder without an entry of its own.</summary>
    public EntrySummary? Entry(string path) => _entries.GetValueOrDefault(path);

    /// <summary>What is directly inside the folder <paramref name="path"/>.</summary>
    public IReadOnlyList<string> ChildrenOf(string path) => _children.TryGetValue(path, out var children) ? children : [];

    /// <summary>The files anywhere inside the folder <paramref name="path"/>.</summary>
    public IEnumerable<EntrySummary> FilesUnder(string path)
    {
        var pending = new Stack<string>([path]);
        while (pending.TryPop(out var folder))
            foreach (var child in ChildrenOf(folder))
            {
                if (IsFolder(child))
                    pending.Push(child);
                else if (Entry(child) is { } entry && IsFile(entry))
                    yield return entry;
            }
    }

    /// <summary>The names of the folders inside <paramref name="path"/>.</summary>
    public IReadOnlyList<string> FolderNamesIn(string path) =>
        [.. ChildrenOf(path).Where(IsFolder).Select(NameOf)];

    private static bool IsInside(string path, HashSet<string> folders)
    {
        for (var parent = ParentOf(path); parent.Length > 0; parent = ParentOf(parent))
            if (folders.Contains(parent))
                return true;

        return false;
    }

    /// <summary>The folder a path is in ("" for the root).</summary>
    public static string ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    /// <summary>The last segment of a path.</summary>
    public static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Whether the entry is a file: not a folder, not a nested dataset.</summary>
    public static bool IsFile(EntrySummary entry) => entry.Type is not (EntryType.Directory or EntryType.DroneDB);
}
