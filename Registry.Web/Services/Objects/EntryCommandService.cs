using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Objects;

/// <summary>Default <see cref="IEntryCommandService"/>.</summary>
public sealed class EntryCommandService : IEntryCommandService
{
    private readonly IDatasetAccessResolver _access;
    private readonly DatasetPathPolicy _paths;
    private readonly IFileSystem _fs;
    private readonly EntryChangeNotifier _changes;
    private readonly EntryJobs _jobs;
    private readonly ILogger<EntryCommandService> _logger;

    public EntryCommandService(IDatasetAccessResolver access, DatasetPathPolicy paths, IFileSystem fs,
        EntryChangeNotifier changes, EntryJobs jobs, ILogger<EntryCommandService> logger)
    {
        _access = access;
        _paths = paths;
        _fs = fs;
        _changes = changes;
        _jobs = jobs;
        _logger = logger;
    }

    public async Task<EntryDto> CreateFolderAsync(string orgSlug, string dsSlug, string? path,
        CancellationToken ct = default)
    {
        var ddb = (await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.EntryCreateFolder, ct: ct)).Ddb;

        // libddb's path rule: no traversal, no absolute path, not reserved
        var folder = _paths.Normalize(path);

        // An entry of any type with that name (letter case ignored, D-040): the one "already exists" answer, before
        // anything is written. A name in a folder that differs in case from the indexed one is created in that folder;
        // an empty directory that the index does not list becomes the folder
        var location = DatasetEntryLookup.LocateNewFolder(ddb, folder);
        folder = location.Path;

        _logger.LogInformation("Adding folder '{Path}' to '{OrgSlug}/{DsSlug}'", folder, orgSlug, dsSlug);
        if (location.AdoptsFolderOnDisk)
            IndexFolderOnDisk(ddb, folder);
        else
            ddb.Add(folder);

        // The entry as indexed, with its real mtime (FR-DEV-13); now when the index cannot give it back. The folder
        // exists by now: a failed read must not turn the creation into an error (a retry would be a 409). Any
        // failure counts (Ddb wraps only a plain DdbException; its subclasses and others pass through), except a
        // cancellation of the request
        var indexed = BestEffort.Get(() => ddb.GetEntry(folder), ex =>
        {
            _logger.LogWarning(ex, "Cannot read back folder '{Path}' of '{OrgSlug}/{DsSlug}'", folder, orgSlug, dsSlug);
            return null;
        }, ct);

        return indexed.ToDto() ??
               new EntryDto { Path = folder, Type = EntryType.Directory, Size = 0, ModifiedTime = WholeSecondsNow() };
    }

    // The empty directory at `folder` becomes the folder as it is: the folder alone is indexed (with the folders above
    // it), not what is in it, and nothing of it is deleted. Add is not used: it indexes the whole tree and then removes
    // the directory with all it holds (a new folder lives in the index only), which would take whatever another request
    // has put into it since the lookup. The directories in it stay on the disk, not indexed, and each becomes a folder
    // the same way when one is created at its name. A directory that went since the lookup is made again, so the index
    // entry and the disk agree
    private void IndexFolderOnDisk(IDDB ddb, string folder)
    {
        _fs.FolderCreate(ddb.GetLocalPath(folder));
        var added = ddb.AddRawBatchWithOptions([folder], stopOnError: true);
        if (added.Errors.Count > 0)
            throw new DdbException(
                $"Cannot add folder '{folder}': {string.Join("; ", added.Errors.Select(e => e.Message))}");
    }

    // mtime is whole Unix seconds, like the index's
    private static DateTime WholeSecondsNow() =>
        DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public async Task<EntryDto> MoveAsync(string orgSlug, string dsSlug, string? sourcePath, string? destPath,
        CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.EntryMove, ct: ct);
        var ddb = access.Ddb;

        var source = _paths.Normalize(sourcePath, "source path");
        var dest = _paths.Normalize(destPath, "destination path");

        // Not while an upload replaces the file at either path
        using var held = await DatasetFileLocks.AcquireAsync(access.Dataset.InternalRef, [source, dest], ct);

        var sourceEntry = ddb.GetEntry(source) ?? throw new NotFoundException("Cannot find source entry: '" + source + "'");

        // Where the destination is (D-040, as for a new folder): its folders in the letter case of the existing ones
        // ("FOLDER/a.txt" with the folder "Folder" is "Folder/a.txt", no sibling folder "FOLDER" appears on a
        // case-sensitive file system), its own name as the request writes it (a rename may change only the case)
        var location = DatasetEntryLookup.Locate(ddb, dest);
        dest = WithName(location.Path, dest);

        // Names compare without regard to case: "folder/x" is inside the folder "Folder"; the entry itself under
        // another case ("a.tif" to "A.tif") is a rename
        if (string.Equals(dest, source, StringComparison.Ordinal) ||
            dest.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
            throw new BadRequestException("Cannot move a path onto itself or one of its descendants");

        var isFolder = sourceEntry.Type == EntryType.Directory;

        if (sourceEntry.Type == EntryType.DroneDB)
            throw new BadRequestException("Cannot move a DroneDB file");

        // An entry of any type that holds the destination name (letter case ignored, D-040) is never replaced: 409 with
        // the one "already exists" message, before the file system is touched. The entry itself does not count, so
        // a rename that only changes the letter case ("a.tif" to "A.tif") goes through
        if (location.Existing is { } existing &&
            !string.Equals(existing.Path, source, StringComparison.Ordinal))
            throw new NameClashException(existing.Path);

        _logger.LogInformation("Moving {Kind} '{Source}' to '{Dest}'", isFolder ? "directory" : "file", source, dest);
        MoveInDataset(ddb, source, dest, isFolder);

        var updatedEntry = ddb.GetEntry(dest) ?? throw new DdbException($"Cannot find destination '{dest}' after move");

        // The entry left its old path: the builds queued for it there are withdrawn, the files that are not built yet
        // get a build at their new path, a companion renamed to the name its main file expects unblocks the build that
        // waited for it, and the files of the folders it left and reached are checked again (a companion file that went
        // or came makes libddb drop the build of its main file)
        var queued = await _changes.EntriesMovedAsync(access, orgSlug, dsSlug, [source], [dest]);

        // A file with another extension may be another type: built again when it is buildable
        if (!queued.Any(b => b.Path == dest) &&
            !string.Equals(Path.GetExtension(source), Path.GetExtension(dest), StringComparison.OrdinalIgnoreCase) &&
            await _jobs.RebuildIfBuildableAsync(access, orgSlug, dsSlug, updatedEntry, queued) != null)
            _logger.LogInformation("Extension changed and file is buildable, triggered a build of '{Path}'", dest);

        return updatedEntry.ToDto();
    }

    // The files go first (the index looks at the moved file to tell its type), then the index, which commits all of the
    // move or none of it: when it refuses, the files go back, so index and disk stay as they were. A folder that is in
    // the index only has no files to move. The folders the move made above the destination go too when it fails, if
    // nothing else is in them: a folder that was there before is never removed
    private void MoveInDataset(IDDB ddb, string source, string dest, bool isFolder)
    {
        var sourceLocal = ddb.GetLocalPath(source);
        var destLocal = ddb.GetLocalPath(dest);
        var createdFolders = _fs.MissingFoldersAbove(destLocal);

        bool movedFiles;
        try
        {
            movedFiles = _fs.MoveEntry(sourceLocal, destLocal, isFolder);
        }
        catch
        {
            RemoveCreatedFolders(createdFolders);
            throw;
        }

        try
        {
            ddb.Move(source, dest);
        }
        catch when (movedFiles)
        {
            // Never thrown over the failure of the index: what is left is logged
            BestEffort.Run(() => _fs.MoveEntry(destLocal, sourceLocal, isFolder),
                ex => _logger.LogError(ex, "Cannot put '{Dest}' back to '{Source}' after the index refused the move",
                    destLocal, sourceLocal));
            RemoveCreatedFolders(createdFolders);
            throw;
        }
    }

    // Never thrown over the failure of the move: a folder that cannot be removed is logged and stays (empty)
    private void RemoveCreatedFolders(IReadOnlyList<string> folders)
    {
        if (folders.Count == 0) return;
        BestEffort.Run(() => _fs.RemoveEmptyFolders(folders),
            ex => _logger.LogWarning(ex, "Cannot remove the folders '{Folders}' a failed move created",
                string.Join("', '", folders)));
    }

    // The folder of `located` followed by the last segment of `requested`
    private static string WithName(string located, string requested)
    {
        var folderEnd = located.LastIndexOf('/');
        var nameStart = requested.LastIndexOf('/') + 1;
        return (folderEnd < 0 ? string.Empty : located[..(folderEnd + 1)]) + requested[nameStart..];
    }

    public Task DeleteAsync(string orgSlug, string dsSlug, string[] paths, CancellationToken ct = default) =>
        DeleteEntriesAsync(orgSlug, dsSlug, paths, PermissionMatrix.EntryDelete, ct);

    public Task DeleteUploadedAsync(string orgSlug, string dsSlug, string[] paths, CancellationToken ct = default) =>
        DeleteEntriesAsync(orgSlug, dsSlug, paths, PermissionMatrix.EntryUpload, ct);

    // What the request needs is the row it is made for: a delete of the user, or the undo of an upload of their own
    private async Task DeleteEntriesAsync(string orgSlug, string dsSlug, string[] paths, PermissionAction required,
        CancellationToken ct)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, required, ct: ct);
        var ddb = access.Ddb;

        _logger.LogInformation("Deleting {PathCount} path(s) from '{OrgSlug}/{DsSlug}'", paths.Length, orgSlug, dsSlug);

        // libddb's path rule (a reserved path is refused like any other invalid path)
        paths = [.. paths.Select(p => _paths.Normalize(p))];

        foreach (var path in paths)
            if (!ddb.EntryExists(path))
                throw PathNotFound(path);

        // A failure of the index keeps its own type (busy: 503, other: 500). A path that another request removed
        // since the check above is answered as a path that was not there; what this request removed is still notified
        var removed = new List<string>();
        foreach (var path in paths)
            if (await RemoveEntryAsync(access, path))
                removed.Add(path);

        if (removed.Count > 0)
            await _changes.EntriesLeftAsync(access, orgSlug, dsSlug, removed);

        // A path this request removed itself (listed twice, or inside a folder it removed) is not one that was gone
        bool RemovedHere(string path) =>
            removed.Any(done => path == done || path.StartsWith(done + "/", StringComparison.Ordinal));
        if (paths.FirstOrDefault(path => !RemovedHere(path)) is { } gone)
            throw PathNotFound(gone);
    }

    // The answer to a path the dataset does not have (any more)
    private static BadRequestException PathNotFound(string path) => new($"Path '{path}' not found in dataset");

    public async Task<DeleteBatchResponse> DeleteBatchAsync(string orgSlug, string dsSlug, string[] paths,
        CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.EntryDelete, ct: ct);
        var ddb = access.Ddb;

        _logger.LogInformation("Deleting a batch of {Count} path(s) from '{OrgSlug}/{DsSlug}'", paths.Length,
            orgSlug, dsSlug);

        var deleted = new List<string>();
        var failed = new Dictionary<string, string>();

        foreach (var requested in paths)
        {
            var check = _paths.Check(requested);
            if (check.Path == null)
            {
                failed[requested] = check.Rejected == EntryPathRejection.Reserved
                    ? "Path is reserved and cannot be deleted"
                    : $"Invalid path ({check.Rejected})";
                continue;
            }

            var path = check.Path;
            await BestEffort.RunAsync(async () =>
            {
                // Not there, or removed by another request since this check
                if (!ddb.EntryExists(path) || !await RemoveEntryAsync(access, path))
                {
                    failed[requested] = "Path not found in dataset";
                    return;
                }

                deleted.Add(path);
            }, ex =>
            {
                _logger.LogWarning("Failed to delete {ObjPath}: {Reason}", path, ex.Message);
                failed[requested] = ex.Message;
            }, CancellationToken.None);
        }

        if (deleted.Count > 0)
            await _changes.EntriesLeftAsync(access, orgSlug, dsSlug, deleted);

        _logger.LogInformation("DeleteBatch complete: {DeletedCount} deleted, {FailedCount} failed",
            deleted.Count, failed.Count);

        return new DeleteBatchResponse { Deleted = [.. deleted], Failed = failed };
    }

    /// <summary>
    /// Removes <paramref name="path"/>: its files leave the dataset folder first (set aside in a trash sibling, a folder
    /// with all that is in it, also what the index does not list), then the index forgets the entry, then the trash is
    /// deleted. The order is libddb's need: inside the removal it reads again the files that take something from the
    /// removed one (the .shp of a removed .prj, .shx or .dbf) and drops what was built with it, and GDAL opens the
    /// companions of a shapefile by their names, so a .prj still on the disk gave the .shp its extent and its place
    /// again, and a .shx its layers. When the index refuses the removal, the files come back: the index and the disk
    /// agree after the delete, and the name is free again (the name rule finds a folder that is only on the disk). A
    /// folder made with New folder is in the index only, with nothing on the disk. What cannot be set aside (a file
    /// another process holds open on Windows) is deleted after the index entry, as best effort, and a trash or a file
    /// that cannot be deleted is logged: a later cleanup removes it. No upload puts a file at the path between the two steps:
    /// it would lose its entry to the removal of the old one. The wait is not cancelled with the request, which still has
    /// to tell what it removed before it.
    /// </summary>
    /// <returns>False when the index no longer had the path: another request removed it after the caller found it (its
    /// removal refuses a path that matches no entry, and removes all it is asked for or nothing). The entry is gone either
    /// way: what this request set aside is deleted, the rest is the other request's to delete.</returns>
    private async Task<bool> RemoveEntryAsync(DatasetAccess access, string path)
    {
        using var held = await DatasetFileLocks.AcquireAsync(access.Dataset.InternalRef, [path], CancellationToken.None);

        var ddb = access.Ddb;
        var isFolder = ddb.GetEntry(path)?.Type == EntryType.Directory;
        var local = ddb.GetLocalPath(path);
        var trash = SetAside(path, local, isFolder);

        _logger.LogInformation("Removing from DDB: {ObjPath}", path);
        try
        {
            ddb.Remove(path);
        }
        catch (InvalidOperationException) when (!ddb.EntryExists(path))
        {
            _logger.LogInformation("{ObjPath} was removed by another request", path);
            if (trash != null)
                DeleteLocal(path, trash, isFolder);
            return false;
        }
        catch when (trash != null)
        {
            // Never thrown over the refusal of the index: what cannot come back is logged
            BestEffort.Run(() => _fs.MoveEntry(trash, local, isFolder),
                ex => _logger.LogError(ex, "Cannot put '{ObjPath}' back from '{Trash}' after the index refused its removal",
                    path, trash));
            throw;
        }

        DeleteLocal(path, trash ?? local, isFolder);
        return true;
    }

    // The files of the entry moved to a trash sibling (a rename in their folder), or null when there is nothing on the
    // disk or it cannot be moved: then they are deleted where they are, once the index forgot them
    private string? SetAside(string path, string local, bool isFolder)
    {
        if (isFolder ? !_fs.FolderExists(local) : !_fs.Exists(local))
            return null;

        var trash = EntryFiles.TrashSibling(local, Guid.NewGuid().ToString("N"));
        return BestEffort.Get(() => _fs.MoveEntry(local, trash, isFolder) ? trash : null, ex =>
        {
            _logger.LogWarning("Cannot set '{ObjPath}' aside before its removal, it is deleted after it: {Reason}", path,
                ex.Message);
            return null;
        });
    }

    // Deletes the files of the removed entry `path` from `local` (its trash, or where they were)
    private void DeleteLocal(string path, string local, bool isFolder) =>
        BestEffort.Run(() =>
        {
            if (!_fs.RemoveEntry(local, isFolder) && !isFolder)
                _logger.LogWarning("Cannot delete local file {ObjPath}: {Reason}", local,
                    $"Cannot find local file '{local}' for object '{path}'");
        }, ex => _logger.LogWarning("Cannot delete local {Kind} {ObjPath}: {Reason}", isFolder ? "folder" : "file",
            local, ex.Message));
}
