using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that extracts a compressed archive stored in a dataset, adding each
/// extracted file to the dataset index exactly as if it had been uploaded
/// individually (spec ExtractArchive). Runs on the Hangfire worker (HTTP-context
/// free) and works entirely through <see cref="IDDB"/>: it writes each entry to disk,
/// re-indexes it with <c>AddRaw</c>, then enqueues a per-file build job for every
/// buildable entry (mirrors <c>ObjectsManager.AddNew</c>). Mutates the dataset in
/// place, so it produces no downloadable artifact.
/// </summary>
public sealed class ArchiveExtractTool : HeavyToolBase<ArchiveExtractTool.Parameters>
{
    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null).</summary>
    public sealed record Parameters(string? SourcePath, string? DestPath, bool? DeleteArchive, bool? Overwrite);

    protected override Parameters ReadParams(ToolParameters p) => new(
        p.Text("sourcePath"),
        p.Text("destPath"),
        p.Flag("deleteArchive"),
        p.Flag("overwrite"));


    private static readonly JsonDocument Schema = JsonDocument.Parse(
        """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["sourcePath"],
          "properties": {
            "sourcePath":    { "type": "string", "minLength": 1, "title": "Archive" },
            "destPath":      { "type": "string", "default": "", "title": "Extract to" },
            "deleteArchive": { "type": "boolean", "default": false, "title": "Delete archive after extraction" },
            "overwrite":     { "type": "boolean", "default": false, "title": "Overwrite existing files" }
          },
          "additionalProperties": false
        }
        """);

    private readonly DatasetArchiveExtractor _archives;
    private readonly ProcessingPlatformSettings _settings;
    private readonly ImportSettings _importSettings;
    private readonly DatasetPathPolicy _paths;
    private readonly VolumeHeadroom _headroom;
    private readonly IFileSystem _fs;
    private readonly TaskFileIndexer _indexer;

    public ArchiveExtractTool(
        DatasetArchiveExtractor archives,
        IOptions<ImportSettings> importSettings, IOptions<ProcessingPlatformSettings> platformSettings,
        DatasetPathPolicy paths,
        VolumeHeadroom headroom,
        TaskFileIndexer indexer,
        IFileSystem fs)
    {
        _fs = fs;
        _headroom = headroom;
        _indexer = indexer;
        _archives = archives;
        _paths = paths;
        _settings = platformSettings.Value;
        _importSettings = importSettings.Value;
    }

    public override string Id => "archive-extract";
    public override string Version => "1";
    public override string Title => "Extract archive";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;
    public override bool ProducesArtifact => false;

    /// <inheritdoc />
    public override bool AddsDatasetFiles => true;
    public override JsonDocument InputSchema => Schema;

    // The archive goes after the commit when the request says so
    protected override System.Collections.Generic.IReadOnlyList<string> SourcesDeletedAfterCommit(Parameters p) =>
        p.DeleteArchive == true && !string.IsNullOrWhiteSpace(p.SourcePath)
            ? [_paths.Normalize(p.SourcePath, "archive path")]
            : [];

    protected override async Task ValidateAsync(HeavyToolRequest request, Parameters args,
        IHeavyToolValidationContext ctx, CancellationToken ct)
    {
        var sourcePath = args.SourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("A source archive path is required.");
        sourcePath = _paths.Normalize(sourcePath, "archive path");

        // Destination: libddb's path rule ("" is the dataset root), an absolute folder is refused
        var destPath = _paths.NormalizeRelativeFolder(args.DestPath);

        // Source must exist, be a file (not a directory) and a supported archive.
        var entry = ctx.Ddb.GetEntry(sourcePath)
                    ?? throw new ArgumentException($"Archive '{sourcePath}' was not found in the dataset.");
        if (entry.Type == EntryType.Directory)
            throw new ArgumentException("The source path is a folder, not an archive.");
        if (!_archives.IsSupported(sourcePath))
            throw new ArgumentException($"'{sourcePath}' is not a supported archive format.");

        // The destination may not be an existing file (in any letter case, D-040): a name clash (409), whatever
        // overwrite says, since overwrite replaces the extracted files, never a file with a folder
        DestinationFolder(ctx.Ddb, destPath);

        // --- Size / quota / disk-space guards ---
        var localArchive = ctx.Ddb.GetLocalPath(sourcePath);
        var archiveSize = entry.Size > 0
            ? entry.Size
            : (_fs.Exists(localArchive) ? _fs.GetFileSize(localArchive) : 0);

        if (_settings.MaxArchiveExtractSizeBytes > 0 && archiveSize > _settings.MaxArchiveExtractSizeBytes)
            throw new ArgumentException(
                $"The archive is too large to extract ({CommonUtils.GetBytesReadable(archiveSize)}). " +
                $"The maximum allowed size is {CommonUtils.GetBytesReadable(_settings.MaxArchiveExtractSizeBytes)}.");

        long? uncompressed;
        try
        {
            uncompressed = _archives.FastUncompressedBytes(localArchive);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"The archive could not be opened: {ex.Message}");
        }

        if (uncompressed is > 0)
        {
            // The uncompressed size is known cheaply only for random-access formats (zip/rar/7z/tar). The storage quota of
            // the owner of the organization is not checked here: HeavyTaskRunner.CheckSubmitAsync checks the plan's estimate
            // (this same size) for submit and retry, and the worker reads the remaining bytes when it writes (FR-XC-26).
            // For compressed tarballs the size is null (computing it would require fully decompressing the archive), so
            // the guards run incrementally during extraction instead - see ExecuteAsync.

            // Free disk space on the dataset volume, keeping the head-room (the safety margin plus
            // libddb's free-disk floor). Runs in both contexts: at execution time it is the worker's
            // disk that matters.
            _headroom.EnsureFree(ctx.Ddb.DatasetFolderPath, uncompressed.Value, _settings.DiskSafetyMarginBytes);
        }
    }

    // The extraction writes many files into a folder: no exact output path to declare (two extractions into one
    // folder are not refused), only the label of the target
    protected override string? Label(Parameters p)
    {
        if (string.IsNullOrWhiteSpace(p.SourcePath))
            return null;
        var dest = _paths.NormalizeRelativeFolder(p.DestPath);
        return $"{_paths.Normalize(p.SourcePath, "archive path")} \u2192 {(dest.Length == 0 ? "/" : dest + "/")}";
    }

    // The folder the archive is extracted into, in the letter case of the existing folders (D-040): the existing
    // folder of that name, or a new one in them. An existing file of that name is a name clash.
    private static string DestinationFolder(IDDB ddb, string destPath)
    {
        if (destPath.Length == 0)
            return destPath;

        var location = DatasetEntryLookup.Locate(ddb, destPath);
        if (location.Existing is { IsFolder: false } file)
            throw new NameClashException(file.Path);
        return location.Path;
    }

    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters args, IHeavyToolValidationContext ctx)
    {
        long? estimate = null;
        long replaced = 0;
        try
        {
            var sourcePath = args.SourcePath;
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                var localArchive = ctx.Ddb.GetLocalPath(sourcePath);
                estimate = _archives.FastUncompressedBytes(localArchive);

                // The files it replaces are counted in the owner's use already: the storage quota checks only the growth
                // (FR-XC-26). Known cheaply only with the estimate (random-access formats)
                if (estimate is > 0 && (args.Overwrite ?? false))
                    replaced = ReplacedBytes(ctx.Ddb, localArchive,
                        DestinationFolder(ctx.Ddb, _paths.NormalizeRelativeFolder(args.DestPath)), overwrite: true);
            }
        }
        catch
        {
            // estimate is best-effort
        }

        return new HeavyToolPlan(estimate, QuotaKey: "archive-extract",
            DefaultFileName: null, ContentType: null, ReplacedBytes: replaced);
    }

    // Whether an entry that holds the name is kept: always without overwrite, and a folder always (a file never replaces it)
    private static Func<EntryLocation, bool> KeepsExisting(bool overwrite) =>
        location => location.Existing is { } existing && (!overwrite || existing.IsFolder);

    // The size the owner's use counts now for the files that an extraction of the archive into destPath replaces (their
    // index entries): none without overwrite, which keeps every existing file
    private long ReplacedBytes(IDDB ddb, string localArchive, string destPath, bool overwrite) =>
        !overwrite
            ? 0
            : _archives.ReplacedBytes(
                new ArchiveExtractionRequest(localArchive, ddb.DatasetFolderPath, destPath,
                    _importSettings.IsExtensionAllowed, KeepsExisting(overwrite: true), MaxBytes: 0, SafetyMarginBytes: 0,
                    Dataset: ddb),
                path => WorkerStorageQuota.IndexedBytes(ddb, path));

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(
        HeavyToolRequest request,
        Parameters args,
        IHeavyToolExecutionContext ctx,
        IProgress<HeavyToolProgress> progress,
        CancellationToken ct)
    {
        var sourcePath = _paths.Normalize(args.SourcePath, "archive path");
        var destPath = DestinationFolder(ctx.Ddb, _paths.NormalizeRelativeFolder(args.DestPath));
        var deleteArchive = args.DeleteArchive ?? false;
        var overwrite = args.Overwrite ?? false;

        var localArchive = ctx.Ddb.GetLocalPath(sourcePath);

        // What the extraction creates is recorded before it is written (FR-XC-27): a cancelled or failed task deletes it,
        // and only it; a file it replaces (overwrite) is not recorded
        var writes = await TaskImportWrites.StartAsync(ctx.WriteRecord, ctx.Dataset, ctx.Ddb.DatasetFolderPath, _fs, ct);

        // One streaming pass through the shared extractor: the path rule decides every entry, the
        // budget (cap, then disk head-room with libddb's floor) every chunk - compressed tarballs have
        // no cheap uncompressed size, so the submit-time guard cannot cover them - and any failure
        // leaves the dataset as it was. Indexing happens only AFTER the extraction, so a rollback has
        // nothing to un-index. The archive is closed before indexing and deleteArchive.
        //
        // The cap is the smaller of the archive limit and what the owner of the organization may still store, read now: it
        // counts only the entries written (FR-XC-26). When it is reached the task fails with the 507 text and the write
        // record rolls the extraction back
        // A file it replaces (overwrite) is counted in the owner's use already: only the growth counts, so the cap gets
        // the size of the files it replaces (read only when a limit applies)
        var (maxBytes, maxBytesMessage) = await WorkerStorageQuota.CapAsync(ctx.Storage, request.OrgSlug,
            _settings.MaxArchiveExtractSizeBytes, () => ReplacedBytes(ctx.Ddb, localArchive, destPath, overwrite), ct);
        var extraction = await _archives.ExtractAsync(
            new ArchiveExtractionRequest(localArchive, ctx.Ddb.DatasetFolderPath, destPath,
                _importSettings.IsExtensionAllowed,
                KeepsExisting(overwrite),
                maxBytes, _settings.DiskSafetyMarginBytes, writes, MaxBytesMessage: maxBytesMessage,
                Dataset: ctx.Ddb),
            new CallbackProgress<ArchiveExtractionProgress>(p => ReportProgress(progress, p, sourcePath)), ct);
        var extractedPaths = extraction.Extracted.ToList();

        ct.ThrowIfCancellationRequested();

        // Index, queue the builds of the buildable files (children of this task), invalidate the caches
        await _indexer.IndexAsync(new TaskFiles(ctx.Ddb, ctx.Dataset, request.OrgSlug, request.DsSlug,
            extractedPaths, ctx.BuildQueue, ctx.TaskId, "extracted files", ExtractedShare, IndexedShare), progress, ct);

        // The task commits before it reports its end: from here it is never cancelled nor rolled back, and a
        // cancel that came first refuses the commit (it throws: the extraction is rolled back, the archive stays), so a
        // cancelled run never logs "Extraction complete" nor reaches 100 %
        await ctx.WriteRecord.MarkCommittedAsync(ct);

        // Optionally remove the source archive (index entry + physical file), once committed
        if (deleteArchive)
        {
            try
            {
                ctx.Ddb.Remove(sourcePath);
                if (_fs.Exists(localArchive))
                    _fs.Delete(localArchive);
                await ctx.WriteRecord.EntriesLeftAsync(ctx.Dataset, [sourcePath]);
                progress.Report(new HeavyToolProgress(1, "cleanup",
                    LogChunk: $"Deleted source archive '{sourcePath}'"));
            }
            catch (Exception ex)
            {
                progress.Report(new HeavyToolProgress(1, "cleanup",
                    LogChunk: $"Could not delete source archive '{sourcePath}': " +
                              JobLogText.UserMessage(ex, ctx.Ddb.DatasetFolderPath)));
            }
        }

        progress.Report(new HeavyToolProgress(1, "done", LogChunk: string.Join('\n', extraction.LogLines())));
        return null;
    }

    private static void ReportProgress(IProgress<HeavyToolProgress> progress, ArchiveExtractionProgress p, string sourcePath)
    {
        if (p.Done == 0)
        {
            // Total 0: a compressed tarball, the count is unknown without decompressing (indeterminate bar)
            progress.Report(new HeavyToolProgress(p.Total > 0 ? 0 : -1, "extracting",
                LogChunk: p.Total > 0 ? $"Extracting {p.Total} file(s) from '{sourcePath}'" : $"Extracting '{sourcePath}'"));
            return;
        }

        progress.Report(new HeavyToolProgress(p.Total > 0 ? ExtractedShare * p.Done / p.Total : -1, "extracting",
            Message: p.Key.Length > 0 ? p.Key : null));
    }

    // The progress of a run: the extraction up to ExtractedShare, the indexing up to IndexedShare, and 1 only for the end
    // of a committed run (the "done" report)
    private const double ExtractedShare = 0.9;
    private const double IndexedShare = 0.99;

    // Reports inline (System.Progress<T> posts to the thread pool)
    private sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }


}
