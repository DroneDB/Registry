using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.Jobs;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks;

/// <summary>The file of the dataset a tool writes, as the request names it (<see cref="DatasetOutputWrite"/>).</summary>
/// <param name="Path">The normalized dataset path of the output.</param>
/// <param name="Overwrite">Whether the request allows replacing a file that holds the name (a 409 otherwise).</param>
public sealed record DatasetOutputRequest(string Path, bool Overwrite)
{
    /// <summary>What the tool logs once the output is resolved (its path in the letter case of the dataset), before
    /// anything is checked on the disk; null for nothing.</summary>
    public Func<string, HeavyToolProgress>? Started { get; init; }

    /// <summary>
    /// The files the native write may make next to the output, as suffixes of its name (GDAL's mask sidecar
    /// <c>.msk</c>). A new output records each that is not there yet, so a failed or cancelled task leaves none behind;
    /// one that was there before the task is never the task's.
    /// </summary>
    public IReadOnlyList<string> CompanionSuffixes { get; init; } = [];
}

/// <summary>Where the output is written, decided on the worker before anything is written.</summary>
/// <param name="Path">The dataset path of the output, in the letter case of the entry it replaces or of the folders it
/// is in.</param>
/// <param name="FullPath">The local path of the output.</param>
/// <param name="Replacing">Whether the output replaces a file that is there: the native write is asked to replace it, and
/// the file is never recorded, so that no rollback deletes the file that was there.</param>
/// <param name="ReplacedBytes">What the owner's use counts already for the file the output replaces (0 for a new file):
/// the storage quota checks only the growth. Read before the write.</param>
public readonly record struct DatasetOutputTarget(string Path, string FullPath, bool Replacing, long ReplacedBytes)
{
    /// <summary>The token of what follows the native write (a check of the quota): see
    /// <see cref="DatasetOutputWrite.AfterWrite"/>.</summary>
    public CancellationToken AfterWrite(CancellationToken ct) => DatasetOutputWrite.AfterWrite(Replacing, ct);
}

/// <summary>The output the tool indexes next.</summary>
/// <param name="Path">Its dataset path.</param>
/// <param name="Replaced">Whether this attempt replaced a file that was there (false when an earlier attempt wrote it).</param>
/// <param name="ByEarlierAttempt">Whether an earlier attempt of the task wrote it: this one writes nothing and only
/// indexes it.</param>
public readonly record struct DatasetOutput(string Path, bool Replaced, bool ByEarlierAttempt)
{
    /// <summary>The token of the index of the output: see <see cref="DatasetOutputWrite.AfterWrite"/>.</summary>
    public CancellationToken IndexToken(CancellationToken ct) => DatasetOutputWrite.AfterWrite(Replaced, ct);
}

/// <summary>
/// The one way a tool writes a file into its dataset with a native call (a masked copy, a merged or an aligned raster, a
/// clip of a point cloud), up to the index, which stays the tool's. The rules it keeps:
/// <list type="bullet">
/// <item>An output an earlier attempt of the task wrote (<see cref="PublishedOutputMarker"/>: it failed after the write,
/// the index was busy) is indexed, never written again.</item>
/// <item>The output is checked again on the worker, as at the submit (<see cref="CheckAtSubmit"/>): a file may have
/// appeared since. A name that differs only in letter case is the existing file; it is replaced only with
/// <c>overwrite</c>, else the 409 of <see cref="NameClashException"/>.</item>
/// <item>A new output, its companions and the folders it needs are in the saved write record of the task before they
/// are written, so a task that ends for any reason deletes them; a file the output replaces is never recorded.</item>
/// <item>A cancel that came meanwhile stops the task before the native write; a file another writer created while the
/// record was saved is kept and refused (409), and is not the task's.</item>
/// <item>The native write replaces a file only when the output replaces one (libddb refuses a file another writer
/// created meanwhile); a failed write keeps the new output recorded, so that a file there is deleted by the rollback.</item>
/// <item>Right after the write the output is marked published, with no cancellation check in between: from there a later
/// attempt indexes it. NOTE: a process crash between the write and the marker leaves the file without it (the retry
/// then refuses it as existing).</item>
/// </list>
/// The tool gives its native write and the quota step of its own (<see cref="WorkerStorageQuota"/>).
/// </summary>
public static class DatasetOutputWrite
{
    /// <summary>
    /// The check of the output at the submit: an existing file is replaced only when the request says so (409 otherwise),
    /// and the output an earlier attempt of the task wrote is its own.
    /// </summary>
    /// <exception cref="NameClashException">The name is held and <paramref name="overwrite"/> is false, or it is a folder.</exception>
    public static void CheckAtSubmit(IHeavyToolValidationContext ctx, IFileSystem fs, string outputPath, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!PublishedOutputMarker.Covers(ctx.Ddb, fs, ctx.PublishedOutput, outputPath))
            DatasetEntryLookup.ResolveOutput(ctx.Ddb, outputPath, overwrite);
    }

    /// <summary>
    /// At the submit, what the owner's use counts already for the file the output replaces (the storage quota checks only
    /// the growth): the size the worker reads before the write, for the file the name resolves to. Best-effort, as the
    /// estimate it goes with: 0 without <paramref name="overwrite"/> or when the name cannot be resolved.
    /// </summary>
    public static long ReplacedBytesAtSubmit(IHeavyToolValidationContext ctx, string outputPath, bool overwrite)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!overwrite)
            return 0;
        try
        {
            return ReplacedBytes(ctx.Ddb, DatasetEntryLookup.ResolveOutput(ctx.Ddb, outputPath, overwrite: true),
                replacing: true);
        }
        catch
        {
            return 0;
        }
    }

    // What the owner's use counts for the file the output at the resolved path replaces (its index entry); 0 for a new file
    private static long ReplacedBytes(Registry.Ports.DroneDB.IDDB ddb, string outputPath, bool replacing) =>
        replacing ? WorkerStorageQuota.IndexedBytes(ddb, outputPath) : 0;

    /// <summary>
    /// The output on the worker, before anything is written: the one an earlier attempt of the task wrote (logged; it is
    /// only indexed, never written again), else the path checked again as at the submit, since a file may have appeared
    /// meanwhile. A name that differs only in letter case is the existing file; it is replaced only with
    /// <paramref name="overwrite"/>, else the 409 of <see cref="NameClashException"/>.
    /// </summary>
    /// <returns>The dataset path of the output, in the letter case of the entry it replaces or of the folders it is in,
    /// and whether an earlier attempt wrote it.</returns>
    public static (string Path, bool ByEarlierAttempt) ResolveAtWorker(IHeavyToolExecutionContext ctx, IFileSystem fs,
        string outputPath, bool overwrite, IProgress<HeavyToolProgress> progress)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(progress);

        var published = ctx.PublishedOutput;
        if (PublishedOutputMarker.Covers(ctx.Ddb, fs, published, outputPath))
        {
            progress.Report(new HeavyToolProgress(-1, "indexing",
                LogChunk: $"'{published}' was written by an earlier attempt"));
            return (published!, true);
        }

        return (DatasetEntryLookup.ResolveOutput(ctx.Ddb, outputPath, overwrite), false);
    }

    /// <summary>
    /// The token of what follows the native write of an output: none when it replaced a file, which is replaced as soon
    /// as the write returns and whose entry must then describe it whatever a cancel says (the tool honours the cancel once
    /// it is indexed); the task's token otherwise.
    /// </summary>
    public static CancellationToken AfterWrite(bool replaced, CancellationToken ct) =>
        replaced ? CancellationToken.None : ct;

    /// <summary>Writes the output with <paramref name="write"/> (see <see cref="DatasetOutputWrite"/>).</summary>
    /// <param name="write">The native write of the tool, then its check of the quota on the file written: it is given the
    /// target and the token of the task.</param>
    public static Task<DatasetOutput> RunAsync(IHeavyToolExecutionContext ctx, IFileSystem fs,
        DatasetOutputRequest output, Func<DatasetOutputTarget, CancellationToken, Task> write,
        IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        return RunAsync(ctx, fs, output, static (_, _) => Task.FromResult(true),
            (target, _, token) => write(target, token), progress, ct);
    }

    /// <summary>Writes the output with <paramref name="write"/> (see <see cref="DatasetOutputWrite"/>).</summary>
    /// <param name="prepare">What the tool reads once the output and its replace are decided and before anything is
    /// recorded (the bytes the owner can still store): a refusal there leaves nothing to roll back.</param>
    /// <param name="write">The native write of the tool, then its check of the quota on the file written: it is given the
    /// target, what <paramref name="prepare"/> read, and the token of the task.</param>
    public static async Task<DatasetOutput> RunAsync<TPrepared>(IHeavyToolExecutionContext ctx, IFileSystem fs,
        DatasetOutputRequest output, Func<DatasetOutputTarget, CancellationToken, Task<TPrepared>> prepare,
        Func<DatasetOutputTarget, TPrepared, CancellationToken, Task> write, IProgress<HeavyToolProgress> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(progress);

        var (outputPath, byEarlierAttempt) = ResolveAtWorker(ctx, fs, output.Path, output.Overwrite, progress);
        if (byEarlierAttempt)
            return new DatasetOutput(outputPath, Replaced: false, ByEarlierAttempt: true);

        if (output.Started?.Invoke(outputPath) is { } started)
            progress.Report(started);

        var outputFullPath = ctx.Ddb.GetLocalPath(outputPath);
        var replacing = output.Overwrite && fs.Exists(outputFullPath);
        if (!replacing && fs.Exists(outputFullPath))
            throw new NameClashException(outputPath);
        var target = new DatasetOutputTarget(outputPath, outputFullPath, replacing,
            ReplacedBytes(ctx.Ddb, outputPath, replacing));

        var prepared = await prepare(target, ct);

        var root = ctx.Ddb.DatasetFolderPath;
        var writes = await TaskImportWrites.StartAsync(ctx.WriteRecord, ctx.Dataset, root, fs, ct);

        // The companions of a new output that are not there yet; one that was there before the task is not its own
        IReadOnlyList<(string Path, string FullPath)> companions = replacing
            ? []
            :
            [
                .. output.CompanionSuffixes
                    .Select(suffix => (Path: outputPath + suffix, FullPath: outputFullPath + suffix))
                    .Where(c => !fs.Exists(c.FullPath))
            ];

        if (!replacing)
        {
            TaskImportWrites.RecordFolders(fs, writes, root, TaskImportWrites.ParentOf(outputPath));
            writes.Record(outputPath);
            foreach (var companion in companions)
                writes.Record(companion.Path);
            await writes.SaveAsync(ct);
            TaskImportWrites.CreateFolder(fs, root, TaskImportWrites.ParentOf(outputPath));
        }

        // A cancel that came meanwhile stops here, before the native write
        ct.ThrowIfCancellationRequested();

        // Created by another writer while the record was saved: kept, and not the task's
        if (!replacing && fs.Exists(outputFullPath))
        {
            await writes.ForgetAsync(outputPath, CancellationToken.None);
            foreach (var companion in companions)
                await writes.ForgetAsync(companion.Path, CancellationToken.None);
            throw new NameClashException(outputPath);
        }

        await write(target, prepared, ct);

        if (!replacing)
            writes.Written(outputPath);
        foreach (var companion in companions.Where(c => fs.Exists(c.FullPath)))
            writes.Written(companion.Path);

        // The very next step after the write and its quota check: no cancellation check stands between them
        ctx.MarkOutputPublished(outputPath);
        return new DatasetOutput(outputPath, Replaced: replacing, ByEarlierAttempt: false);
    }
}
