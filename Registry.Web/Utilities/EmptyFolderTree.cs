using System;
using System.Collections.Generic;
using System.IO;
using Registry.Ports.DroneDB;

namespace Registry.Web.Utilities;

/// <summary>
/// Reads whether a directory on the disk holds nothing: only directories, at any depth (a tree of empty directories
/// holds nothing). What a delete of an earlier build left behind when it removed the entries of a folder and not the
/// folder (<see cref="DatasetEntryLookup.LocateNewFolder"/>). A symbolic link is never followed and never counts as
/// nothing: a link at the path, or anywhere in the tree, makes it hold something; so does a ".ddb" directory, which
/// makes a folder a dataset of its own. Reads only, never changes the disk.
/// </summary>
internal static class EmptyFolderTree
{
    // Every entry of a directory, hidden ones too, in one level: the tree is walked here, so that a link to a
    // directory is seen as a link and never entered
    private static readonly EnumerationOptions OneLevel = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        MatchType = MatchType.Simple,
        RecurseSubdirectories = false
    };

    /// <summary>
    /// Whether <paramref name="localPath"/> is a directory, not a link, whose tree holds no file, no link and no
    /// ".ddb" directory. False when nothing is there, for a file or a link, and for a tree that cannot be read in full.
    /// </summary>
    public static bool HoldsNothing(string? localPath)
    {
        if (string.IsNullOrEmpty(localPath))
            return false;

        var root = new DirectoryInfo(localPath);
        if (!root.Exists || IsLink(root))
            return false;

        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        try
        {
            while (pending.Count > 0)
            {
                foreach (var entry in pending.Pop().EnumerateFileSystemInfos("*", OneLevel))
                {
                    if (entry is not DirectoryInfo child || IsLink(child) ||
                        string.Equals(child.Name, IDDB.DatabaseFolderName, StringComparison.OrdinalIgnoreCase))
                        return false;
                    pending.Push(child);
                }
            }
        }
        catch (IOException)
        {
            // A part of the tree went or cannot be read: not known to hold nothing
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    /// <summary>Whether a symbolic link (or another reparse point) is at <paramref name="localPath"/>.</summary>
    public static bool IsLink(string? localPath)
    {
        if (string.IsNullOrEmpty(localPath))
            return false;

        // The attributes of a path that is not there read as all set: they are asked only of an entry that is
        var file = new FileInfo(localPath);
        var folder = new DirectoryInfo(localPath);
        return file.LinkTarget is not null || (file.Exists && IsLink(file)) || (folder.Exists && IsLink(folder));
    }

    private static bool IsLink(FileSystemInfo entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null;
}
