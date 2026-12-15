using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Services.Adapters;

namespace Registry.Web.Utilities;

/// <summary>An entry of a dataset that holds a name: its dataset path (in its own letter case) and whether it is a folder.</summary>
/// <param name="Path">Dataset-relative path of the entry.</param>
/// <param name="IsFolder">Whether the entry is a folder.</param>
public sealed record ExistingEntry(string Path, bool IsFolder);

/// <summary>Where a name is in a dataset (<see cref="DatasetEntryLookup.Locate"/>).</summary>
/// <param name="Path">The dataset path to write it at, in the letter case of the existing entries.</param>
/// <param name="Existing">The entry that already holds the name, or null when it is free.</param>
public sealed record EntryLocation(string Path, ExistingEntry? Existing);

/// <summary>Where a new folder goes (<see cref="DatasetEntryLookup.LocateNewFolder"/>).</summary>
/// <param name="Path">The dataset path of the folder.</param>
/// <param name="AdoptsFolderOnDisk">True when an empty directory that the index does not list is at that path: it
/// becomes the folder as it is, so the caller indexes it and deletes or moves nothing of it.</param>
public sealed record NewFolderLocation(string Path, bool AdoptsFolderOnDisk);

/// <summary>
/// The one lookup of "does this name already exist" for what the Registry writes into a dataset
/// (<see cref="InputRules.NamesClashIgnoringCase"/>): names in a folder clash without regard to letter case, so
/// <c>Images/A.tif</c> finds <c>images/a.tif</c>. Each folder level is one index query for that name (libddb's
/// name pattern ignores the case of ASCII letters), then the disk for a file the index does not list: never a listing
/// of the folder. A tool output, an import, an extraction and a rename ask it,
/// and refuse a clash with <see cref="NameClashException"/> (409 with <c>conflictPath</c>). It reads the index and the
/// disk and never changes either.
/// </summary>
public static class DatasetEntryLookup
{
    /// <summary>
    /// The entry that holds <paramref name="path"/>: an indexed entry whose path matches it without regard to
    /// letter case (each segment), or a file or folder on disk at that path that the index does not list.
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path (see <see cref="DatasetPathPolicy.Normalize"/>).</param>
    /// <returns>The existing entry, or null when the name is free.</returns>
    public static ExistingEntry? FindExisting(IDDB ddb, string path) => Locate(ddb, path).Existing;

    /// <summary>
    /// Refuses <paramref name="path"/> when a folder it is in is a file, or when a file or folder on the disk that the
    /// index does not list holds the name: the placement rule of <see cref="Locate"/> for a writer that decides on the
    /// indexed entry itself (a copy, a transfer). Such a writer places its copy beside the name and renames it there,
    /// which cannot go over what the disk has, so the name is refused before anything is written.
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path.</param>
    /// <exception cref="ConflictException">A folder the path is in is a file (409, noRetry).</exception>
    /// <exception cref="NameClashException">An entry that only the disk has holds the name (409).</exception>
    public static void RequirePlaceable(IDDB ddb, string path)
    {
        if (Locate(ddb, path).Existing is { } existing && !ddb.EntryExists(existing.Path))
            throw new NameClashException(existing.Path);
    }

    /// <summary>
    /// Where a new folder named <paramref name="path"/> is created: the path of <see cref="Locate"/> when the name is
    /// free, or the path of the directory that holds it when that is an empty directory left on the disk (one that the
    /// index does not list and whose tree holds no file and no link, as a delete of an earlier build left them). That
    /// directory becomes the new folder as it is, in its own letter case. Only a writer that creates a folder takes such
    /// a name: a file, or a move, a copy or a transfer of an entry, at that name would need the directory removed first,
    /// and that is not safe while another request may be writing into it (the requests that write into a dataset are not
    /// run one at a time), so they get the 409 of any name that is held.
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path.</param>
    /// <returns>The path of the folder, and whether the directory that is there becomes it.</returns>
    /// <exception cref="ConflictException">A folder the path is in is a file (409, noRetry).</exception>
    /// <exception cref="NameClashException">Any other entry holds the name (409).</exception>
    public static NewFolderLocation LocateNewFolder(IDDB ddb, string path)
    {
        var location = Locate(ddb, path);
        if (location.Existing is not { } existing)
            return new NewFolderLocation(location.Path, AdoptsFolderOnDisk: false);

        return IsEmptyFolderLeftOnDisk(ddb, existing)
            ? new NewFolderLocation(existing.Path, AdoptsFolderOnDisk: true)
            : throw new NameClashException(existing.Path);
    }

    // Whether the entry that holds a name is an empty directory left on the disk: a folder that the index does not list
    // at its own spelling (the index and the disk may not fold letter case by one rule, so an indexed folder can be found
    // on the disk only, as an indexed "été" is for "Été" by an index that folds ASCII letters only, and must not be
    // taken for an unlisted one), not a name that the Registry or libddb reserves in any letter case, with no link from
    // the dataset folder down to it, and whose tree holds no file and no link. Reads only
    private static bool IsEmptyFolderLeftOnDisk(IDDB ddb, ExistingEntry existing) =>
        existing.IsFolder &&
        !ddb.EntryExists(existing.Path) &&
        !DatasetPathPolicy.HasReservedSegmentInAnyCase(existing.Path) &&
        !HasLinkAbove(ddb, existing.Path) &&
        EmptyFolderTree.HoldsNothing(ddb.GetLocalPath(existing.Path));

    // Whether a folder above `path` (below the dataset folder) is a link on the disk
    private static bool HasLinkAbove(IDDB ddb, string path)
    {
        for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
            if (EmptyFolderTree.IsLink(ddb.GetLocalPath(path[..slash])))
                return true;
        return false;
    }

    /// <summary>The indexed entry at <paramref name="path"/>: the one "the entry must exist" check of the requests that act on an entry.</summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path (the dataset root, "", has no entry).</param>
    /// <exception cref="NotFoundException">The path is not in the index (404).</exception>
    public static Entry Require(IDDB ddb, string path)
    {
        ArgumentNullException.ThrowIfNull(ddb);
        return ddb.GetEntry(path) ?? throw new NotFoundException($"Cannot find entry: '{path}'");
    }

    /// <summary>
    /// The artifact of <paramref name="role"/> of the entry's own build: the one "the entry must be built" check of the
    /// tools that read what a build made. A build that lacks the role is not complete (yet), whatever else it lists: a
    /// legacy artifact listed in its place is not it.
    /// </summary>
    /// <param name="build">The build of the entry, as <c>GetBuildArtifacts</c> of the dataset lists it.</param>
    /// <param name="role">The role the tool reads (<see cref="ArtifactRoles"/>).</param>
    /// <param name="notBuilt">The message of the 404, in the words of the tool.</param>
    /// <exception cref="NotFoundException">The entry has no own build with that artifact (404).</exception>
    public static BuildArtifact RequireBuilt(EntryBuildArtifacts build, string role, string notBuilt)
    {
        ArgumentNullException.ThrowIfNull(build);
        return (build.IsOwnBuild() ? build.Build!.Find(role) : null) ?? throw new NotFoundException(notBuilt);
    }

    /// <summary>
    /// Where <paramref name="path"/> is in the dataset: the existing entry that holds it, if any, and the path
    /// to write it at. That path keeps the letter case of the existing entries: of the entry itself, or, for a free
    /// name, of the folders it is in (<c>Out/new.tif</c> in the indexed folder <c>out</c> is <c>out/new.tif</c>, so
    /// no sibling folder <c>Out</c> appears on a case-sensitive file system).
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path.</param>
    /// <returns>The path to write and the existing entry (null when the name is free).</returns>
    /// <exception cref="ConflictException">A folder the path is in is a file (409, noRetry): nothing can be placed
    /// there, whoever writes it (a new folder, an upload, a move, a copy, a tool output).</exception>
    public static EntryLocation Locate(IDDB ddb, string path)
    {
        ArgumentNullException.ThrowIfNull(ddb);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (ddb.EntryExists(path))
            return new EntryLocation(path, new ExistingEntry(path, ddb.GetEntry(path)?.Type == EntryType.Directory));

        // An indexed entry, or one on disk that the index does not list (an interrupted write, a file copied in by
        // hand), which is replaced just the same
        var (found, located, indexedType) = WalkIgnoringCase(ddb, path);
        if (!found)
            return new EntryLocation(located, null);
        var isFolder = indexedType is { } type
            ? type == EntryType.Directory
            : IsFolderOnDisk(ddb, located);
        return new EntryLocation(located, new ExistingEntry(located, isFolder));
    }

    /// <summary>
    /// Where an output named <paramref name="path"/> is written: the path of <see cref="Locate"/> when the name is
    /// free, the path of the existing entry when <paramref name="overwrite"/> allows replacing it (a name that differs
    /// only in letter case replaces that entry).
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="path">A normalized dataset path.</param>
    /// <param name="overwrite">Whether the request allows replacing an existing file.</param>
    /// <returns>The dataset path to write.</returns>
    /// <exception cref="NameClashException">The name exists and <paramref name="overwrite"/> is false, or the name is a folder.</exception>
    public static string ResolveOutput(IDDB ddb, string path, bool overwrite)
    {
        var location = Locate(ddb, path);
        if (location.Existing is not { } existing)
            return location.Path;

        // A folder is never replaced by a file
        if (!overwrite || existing.IsFolder)
            throw new NameClashException(existing.Path);

        return existing.Path;
    }

    // What a folder enumeration of NameOnDisk sees: hidden entries too, any letter case
    private static readonly EnumerationOptions OneNameIgnoringCase = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    // The lookup of one name in the index and then on disk, a segment at a time (Locate): each segment costs one index
    // query filtered by the name and, when the index has no such entry, one folder enumeration filtered by it. Returns
    // whether every segment matched, the path in the case of the segments that did followed by the others, and the
    // indexed type of the last one (null when only the disk has it). A segment above the last that is a file refuses
    // the path (FileInPath)
    private static (bool Found, string Path, EntryType? IndexedType) WalkIgnoringCase(IDDB ddb, string path)
    {
        EntryType? indexedType = null;
        var (found, located) = Walk(path, (folder, name, isLast) =>
        {
            var indexed = IndexedChild(ddb, folder, name);
            indexedType = indexed?.Type;
            var held = indexed is null ? NameOnDisk(ddb.GetLocalPath(folder), name) : NameOf(indexed.Path);
            if (held is null || isLast)
                return held;

            var heldPath = Join(folder, held);
            var isFolder = indexed is null
                ? IsFolderOnDisk(ddb, heldPath)
                : indexed.Type == EntryType.Directory;
            return isFolder ? held : throw FileInPath(path, heldPath);
        });
        return (found, located, indexedType);
    }

    // Whether the entry at `path` that only the disk has is a folder
    private static bool IsFolderOnDisk(IDDB ddb, string path) => Directory.Exists(ddb.GetLocalPath(path));

    // A file cannot hold anything: the request names a path below it. A conflict with what the dataset holds (409), with
    // no conflictPath, as no "replace" can make the path possible
    private static ConflictException FileInPath(string path, string file) =>
        new($"Cannot place '{path}': '{file}' is a file, not a folder") { NoRetry = true };

    // The one walk of a path under the name rule, a segment at a time: `child` gives the name, in its own letter case, of
    // the entry of the folder (the path so far, in that case) that holds the segment (the exact name first), or null when
    // there is none (or it cannot hold the rest of the path: a file in the middle). Returns whether every segment
    // matched, and the path in the case of the segments that did followed by the others as they are
    private static (bool Found, string Path) Walk(string path, Func<string, string, bool, string?> child)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;

        for (var i = 0; i < segments.Length; i++)
        {
            var name = child(current, segments[i], i == segments.Length - 1);
            if (name is null)
                return (false, Join(current, string.Join('/', segments[i..])));

            current = Join(current, name);
        }

        return (segments.Length > 0, segments.Length > 0 ? current : path);
    }

    // The indexed child of `folder` called `name` without regard to case (the exact name first), or null. libddb's
    // pattern matches '*' and '?' as wildcards and ASCII letters in any case: the names are compared here again
    private static EntrySummary? IndexedChild(IDDB ddb, string folder, string name)
    {
        var children = (ddb.FindSummaries(new EntryQuery(folder, Recursive: false, NamePattern: name)) ?? [])
            .Where(c => c.Path is { Length: > 0 } && string.Equals(ParentOf(c.Path), folder, StringComparison.Ordinal))
            .ToList();

        return children.FirstOrDefault(c => string.Equals(NameOf(c.Path), name, StringComparison.Ordinal))
               ?? children.FirstOrDefault(c => string.Equals(NameOf(c.Path), name, StringComparison.OrdinalIgnoreCase));
    }

    // The name of the entry of `folder` called `name` without regard to letter case (the exact name first), or null
    private static string? NameOnDisk(string? folder, string name)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return null;

        // A wildcard in the name would match other names too: the filter below then does all the matching
        var pattern = name.IndexOfAny(['*', '?']) >= 0 ? "*" : name;
        string? match = null;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder, pattern, OneNameIgnoringCase))
        {
            var candidate = Path.GetFileName(entry);
            if (string.Equals(candidate, name, StringComparison.Ordinal))
                return candidate;
            if (match is null && string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                match = candidate;
        }

        return match;
    }

    private static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>The folder of the dataset path <paramref name="path"/> ("" for the root of the dataset).</summary>
    internal static string ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string NameOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>
    /// The lookup of <see cref="Locate"/> for a writer that places many names in one run (an archive extraction): the
    /// names of a folder are listed once (the index, then the disk), whatever the number of names asked in it, and the
    /// names that the run claims are added to that view, so a name asked later finds them. The rule is the same walk
    /// (the exact name first, then without regard to letter case): <c>A/2.jpg</c> goes into the folder <c>a</c> that
    /// the run created for <c>a/1.jpg</c>, and a second spelling of a claimed file is told by <see cref="WasClaimed"/>.
    /// Not thread-safe: one run, one caller.
    /// </summary>
    public sealed class Resolver(IDDB? ddb)
    {
        private sealed record Child(string Name, bool IsFolder, bool Claimed);

        // The entries of one folder: by exact name, and by name without regard to letter case (the first one listed)
        private sealed class Folder
        {
            public readonly Dictionary<string, Child> Exact = new(StringComparer.Ordinal);
            public readonly Dictionary<string, Child> IgnoringCase = new(StringComparer.OrdinalIgnoreCase);

            public void Add(Child child)
            {
                Exact.TryAdd(child.Name, child);
                IgnoringCase.TryAdd(child.Name, child);
            }

            public Child? Find(string name) =>
                Exact.TryGetValue(name, out var exact) ? exact : IgnoringCase.GetValueOrDefault(name);
        }

        private readonly Dictionary<string, Folder> _folders = new(StringComparer.Ordinal);
        private readonly HashSet<string> _claimedFiles = new(StringComparer.Ordinal);

        /// <summary>
        /// Where <paramref name="path"/> is: as <see cref="DatasetEntryLookup.Locate"/> does for the dataset, and for the
        /// names claimed by this run (they are never <see cref="EntryLocation.Existing"/>: they are the run's own).
        /// </summary>
        /// <param name="path">A normalized dataset path.</param>
        public EntryLocation Locate(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);

            Child? last = null;
            var (found, located) = Walk(path, (folder, name, isLast) =>
            {
                var child = FolderOf(folder).Find(name);
                // A file cannot hold the rest of the path
                if (child is null || (!isLast && !child.IsFolder))
                    return null;

                last = child;
                return child.Name;
            });

            return !found || last is not { Claimed: false } existing
                ? new EntryLocation(located, null)
                : new EntryLocation(located, new ExistingEntry(located, existing.IsFolder));
        }

        /// <summary>
        /// Takes the name of <paramref name="location"/> (from <see cref="Locate"/>) for this run: the file and the folders
        /// above it that do not exist yet are added to the view, in the letter case of the location.
        /// </summary>
        public void Claim(EntryLocation location)
        {
            var segments = location.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var folder = string.Empty;
            for (var i = 0; i < segments.Length; i++)
            {
                var isFile = i == segments.Length - 1;
                // A folder that is not in the view was not found by the walk: it is new, and empty
                var view = FolderOf(folder, isNew: true);
                if (view.Find(segments[i]) is null)
                    view.Add(new Child(segments[i], !isFile, Claimed: true));

                folder = Join(folder, segments[i]);
            }

            _claimedFiles.Add(location.Path);
        }

        /// <summary>Whether this run claimed the file at <paramref name="path"/> (a path of <see cref="Locate"/>).</summary>
        public bool WasClaimed(string path) => _claimedFiles.Contains(path);

        // The view of a folder, listed on first use: the index (one query for its children), then what the disk has that
        // the index does not list. A folder of the run that is new is empty: nothing to list
        private Folder FolderOf(string folder, bool isNew = false)
        {
            if (_folders.TryGetValue(folder, out var known))
                return known;

            var view = new Folder();
            _folders[folder] = view;
            if (isNew || ddb is null)
                return view;

            foreach (var entry in ddb.FindSummaries(new EntryQuery(folder, Recursive: false)) ?? [])
            {
                if (entry.Path is { Length: > 0 } && string.Equals(ParentOf(entry.Path), folder, StringComparison.Ordinal))
                    view.Add(new Child(NameOf(entry.Path), entry.Type == EntryType.Directory, Claimed: false));
            }

            var local = ddb.GetLocalPath(folder);
            var onDisk = string.IsNullOrEmpty(local) ? null : new DirectoryInfo(local);
            if (onDisk is not { Exists: true })
                return view;

            foreach (var info in onDisk.EnumerateFileSystemInfos("*", OneNameIgnoringCase))
                if (!view.Exact.ContainsKey(info.Name))
                    view.Add(new Child(info.Name, info is DirectoryInfo, Claimed: false));

            return view;
        }
    }
}
