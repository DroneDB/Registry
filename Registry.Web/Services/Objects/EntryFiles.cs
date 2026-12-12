using System.Collections.Generic;
using System.IO;
using System.Linq;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The local files of a dataset entry, a folder (with its tree) or a file: the one copy of the
/// "folder or file" choice the entry commands and their rollbacks make.
/// </summary>
internal static class EntryFiles
{
    /// <summary>
    /// Whether the entry at <paramref name="path"/> has anything on the disk: a file does (one that is missing is the
    /// failure of what reads it), a folder only when it exists, because a folder made with New folder is in the index
    /// and nowhere else. The one rule of what a copy or a move of an entry has to do to the disk.
    /// </summary>
    public static bool HasLocalFiles(this IFileSystem fs, string path, bool isFolder) =>
        !isFolder || fs.FolderExists(path);

    /// <summary>
    /// Copies the entry at <paramref name="source"/> to <paramref name="destination"/>: a folder that is in the index
    /// only has nothing to copy, its copy is an empty folder.
    /// </summary>
    public static void CopyEntry(this IFileSystem fs, string source, string destination, bool isFolder)
    {
        if (!fs.HasLocalFiles(source, isFolder))
            fs.FolderCreate(destination);
        else if (isFolder)
            fs.FolderCopy(source, destination);
        else
            fs.Copy(source, destination);
    }

    /// <summary>
    /// Moves the entry at <paramref name="source"/> to <paramref name="destination"/>, creating the folder above the
    /// destination: a folder that is in the index only has nothing to move, and the disk is left alone.
    /// </summary>
    /// <returns>Whether files were moved (false for a folder that is in the index only).</returns>
    public static bool MoveEntry(this IFileSystem fs, string source, string destination, bool isFolder)
    {
        if (!fs.HasLocalFiles(source, isFolder))
            return false;

        fs.EnsureParentFolderExists(destination);
        if (isFolder)
            fs.FolderMove(source, destination);
        else
            fs.Move(source, destination);
        return true;
    }

    /// <summary>
    /// The folders above <paramref name="path"/> that are not on the disk, the innermost first: those a move to
    /// <paramref name="path"/> creates (<see cref="MoveEntry"/>), so that a move that fails can take them away again
    /// (<see cref="RemoveEmptyFolders"/>). The folders keep the separator of <paramref name="path"/>.
    /// </summary>
    public static IReadOnlyList<string> MissingFoldersAbove(this IFileSystem fs, string path)
    {
        var missing = new List<string>();
        for (var folder = ParentOf(path); !string.IsNullOrEmpty(folder) && !fs.FolderExists(folder);
             folder = ParentOf(folder))
            missing.Add(folder);
        return missing;
    }

    /// <summary>
    /// The folder above <paramref name="path"/> in the separator <paramref name="path"/> uses: a local path of a
    /// dataset is '/' separated on every OS (<c>IDDB.GetLocalPath</c>), and <see cref="Path.GetDirectoryName(string)"/>
    /// writes '\' on Windows, so the folders it gives would not be the ones the caller knows by name.
    /// </summary>
    private static string? ParentOf(string path)
    {
        var parent = Path.GetDirectoryName(path);
        return parent is null || path.Contains('\\') ? parent : parent.ToDdbPath();
    }

    /// <summary>
    /// Deletes the folders of <paramref name="folders"/>, the innermost first, that are still on the disk and empty,
    /// and stops at the first one that holds anything (the folders above it hold it too): what undoes the folders a
    /// failed move created. A folder that is not empty is never deleted, also when something lands in it meanwhile
    /// (the delete is not recursive).
    /// </summary>
    public static void RemoveEmptyFolders(this IFileSystem fs, IReadOnlyList<string> folders)
    {
        foreach (var folder in folders)
        {
            if (!fs.FolderExists(folder)) continue;
            if (fs.EnumerateFileSystemEntries(folder).Any()) return;
            fs.FolderDelete(folder, recursive: false);
        }
    }

    /// <summary>
    /// The sibling an entry at <paramref name="path"/> is set aside in until the index agrees to forget it or to replace
    /// it: a rename in its own folder (one volume), under a name no reader of the entry looks for (GDAL opens the
    /// companions of a shapefile by their names), and that comes back by the rename the other way.
    /// <paramref name="token"/> keeps two requests apart.
    /// </summary>
    public static string TrashSibling(string path, string token) => path + ".trash-" + token;

    /// <summary>Deletes the entry at <paramref name="path"/>, when it exists.</summary>
    /// <returns>Whether there was something to delete.</returns>
    public static bool RemoveEntry(this IFileSystem fs, string path, bool isFolder)
    {
        if (isFolder)
        {
            if (!fs.FolderExists(path))
                return false;
            fs.FolderDelete(path);
            return true;
        }

        if (!fs.Exists(path))
            return false;
        fs.Delete(path);
        return true;
    }

    /// <summary>The files of <paramref name="entry"/> the index lists: the entry itself, or every file under a folder.</summary>
    public static string[] IndexedFilesOf(this IDDB ddb, Entry entry) =>
        entry.Type == EntryType.Directory
            ? ddb.FindSummaries(EntryQuery.Under(entry.Path)).Where(item => item.Type != EntryType.Directory)
                .Select(item => item.Path).ToArray()
            : [entry.Path];
}
