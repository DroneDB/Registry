using Registry.Ports;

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
}
