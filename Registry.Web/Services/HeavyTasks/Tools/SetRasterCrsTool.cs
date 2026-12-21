using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Jobs;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that writes a coordinate system into GeoTIFF files, in the files themselves: the pixels and the
/// coordinates stay, only the label of the coordinates changes (a file saved with a local or a missing coordinate
/// system gets a position on the map). One task changes 1 to <see cref="RasterCrsRequests.MaxPaths"/> files, one after
/// the other; libddb replaces each file in one rename of a copy, so a file has its old or its new content at all times.
/// <para>The tool has no write record: each file is its own commit. After each file it is indexed, its caches are
/// invalidated and its build is queued as a child of the task, when the file changed or when its entry has no good
/// build. A cancel is honored between two files, and a file that was replaced when it arrived is indexed and built
/// anyway; the files not reached stay as they were. A task that the server lost runs again from the first file: a
/// file that has the coordinate system already is not written again (libddb answers <c>changed: false</c>), it is
/// indexed and built if it needs it. A file that fails does not stop the others: the task ends failed and names
/// each file and why. A failure of the index or of the queue of a build that passes (<see cref="DdbRetriedJob.IsRetried"/>)
/// is not one file's: it ends the run, for the retry policy of the task to run it again from the first file.</para>
/// <para>The tool declares its files as outputs only, so a task that writes one of them refuses a second one with 409;
/// it adds no file (<see cref="IHeavyTool.AddsDatasetFiles"/> is false), so a full storage quota does not refuse it.</para>
/// </summary>
public sealed class SetRasterCrsTool(DatasetPathPolicy paths, TaskFileIndexer indexer)
    : HeavyToolBase<SetRasterCrsTool.Parameters>
{
    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null).</summary>
    public sealed record Parameters(IReadOnlyList<string>? Paths, string? Crs);

    /// <summary>The tool id (<see cref="HeavyToolIds.SetRasterCrs"/>).</summary>
    public const string ToolId = HeavyToolIds.SetRasterCrs;

    /// <summary>The name of the parameter that lists the files (dataset paths).</summary>
    public const string PathsParam = "paths";

    /// <summary>The name of the parameter that carries the coordinate system.</summary>
    public const string CrsParam = RasterCrsRequests.CrsField;

    protected override Parameters ReadParams(ToolParameters p) => new(p.Strings(PathsParam), p.Text(CrsParam));

    private static readonly JsonDocument Schema = JsonDocument.Parse(
        $$"""
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["paths", "crs"],
          "properties": {
            "paths": {
              "type": "array",
              "items": { "type": "string" },
              "minItems": 1,
              "maxItems": {{RasterCrsRequests.MaxPaths}},
              "description": "Dataset-relative paths of the GeoTIFF files (.tif, .tiff, .cog) that get the coordinate system."
            },
            "crs": {
              "type": "string",
              "minLength": 1,
              "maxLength": {{RasterCrsRequests.MaxCrsLength}},
              "description": "The coordinate system: an EPSG code (EPSG:2193), WKT or a PROJ string. It must put the files on the earth (projected or geographic)."
            }
          },
          "additionalProperties": false
        }
        """);

    public override string Id => ToolId;
    public override string Version => "1";
    public override string Title => "Set Coordinate System";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;

    /// <summary>Changing a file of the dataset is editing it: <c>entry.edit</c>, as the preview and suggestions endpoints.</summary>
    public override PermissionAction? SubmitAction => PermissionMatrix.EntryEdit;

    public override bool ProducesArtifact => false;

    /// <summary>The files are rewritten by GDAL inside the task, so the task runs on the builds queue.</summary>
    public override bool RunsNativeBuild => true;

    public override JsonDocument InputSchema => Schema;

    protected override IReadOnlyList<string> OutputPaths(Parameters p) => Files(p);

    protected override string? Label(Parameters p) => Files(p) is { Count: > 0 } files
        ? files.Count == 1 ? files[0] : $"{files.Count} files"
        : null;

    protected override Task ValidateAsync(HeavyToolRequest request, Parameters args,
        IHeavyToolValidationContext ctx, CancellationToken ct)
    {
        var files = Files(args);
        var crs = RasterCrsRequests.RequireCrs(args.Crs);

        // The index is read at the submit only. On the worker the task has been admitted already: a file that is gone by
        // then fails alone, with the other files done, and does not fail the whole task before it starts
        if (ctx is not IHeavyToolExecutionContext)
            RasterCrsRequests.RequireEligible(ctx.Ddb, files);

        // The text is libddb's to judge, and it reads no file for that
        RasterCrsRequests.CheckText(ctx.Ddb, crs);
        return Task.CompletedTask;
    }

    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters args, IHeavyToolValidationContext ctx)
        => new(EstimatedOutputBytes: null, QuotaKey: ToolId, DefaultFileName: null, ContentType: null);

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(
        HeavyToolRequest request,
        Parameters args,
        IHeavyToolExecutionContext ctx,
        IProgress<HeavyToolProgress> progress,
        CancellationToken ct)
    {
        var files = Files(args);
        var crs = RasterCrsRequests.RequireCrs(args.Crs);
        var failures = new List<string>();

        for (var i = 0; i < files.Count; i++)
        {
            // A cancel is honored between two files, never inside the work of one that was replaced
            ct.ThrowIfCancellationRequested();
            var path = files[i];
            var fraction = (double)i / files.Count;

            // libddb's answer for the file, once it has one: from there the failure is the index's
            RasterCrsChange? change = null;
            await BestEffort.RunAsync(
                async () =>
                {
                    change = await SetAsync(ctx, path, crs, fraction, progress, ct);
                    await IndexAsync(request, ctx, path, change, progress, ct);
                },
                ex =>
                {
                    // The index or the queue of the build failed with an error that passes (the index or the build lock
                    // busy, a retryable error of libddb): the retry policy of the task runs it again from the first file,
                    // which writes no file a second time and indexes and builds this one. Kept as a failure of this file,
                    // it would leave a replaced file with the entry of its old content, and no build
                    if (change is not null && DdbRetriedJob.IsRetried(ex))
                        ExceptionDispatchInfo.Throw(ex);

                    var reason = JobLogText.UserMessage(ex, ctx.Ddb.DatasetFolderPath);
                    if (change is { Changed: true })
                        reason = $"the coordinate system was set, but the file could not be indexed: {reason}";
                    failures.Add($"'{path}': {reason}");
                    progress.Report(new HeavyToolProgress(fraction, "failed", LogChunk: $"{path}: failed: {reason}"));
                }, ct);
        }

        if (failures.Count > 0)
            throw new RasterCrsFailedException(
                $"Failed for {failures.Count} of {files.Count} file(s). {string.Join("; ", failures)}");

        progress.Report(new HeavyToolProgress(1, "done", LogChunk: $"Set the coordinate system of {files.Count} file(s)"));
        return null;
    }

    // One file: libddb writes it. The file is replaced by a rename, so a call that returns changed has replaced it
    private static async Task<RasterCrsChange> SetAsync(IHeavyToolExecutionContext ctx, string path, string crs,
        double fraction, IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        progress.Report(new HeavyToolProgress(fraction, "setting", LogChunk: $"{path}: setting the coordinate system"));
        var change = await Task.Run(() => ctx.Ddb.SetRasterCrs(path, crs), ct);

        progress.Report(new HeavyToolProgress(fraction, "indexing", LogChunk: change.Changed
            ? $"{path}: {Describe(change.Previous)} -> {Describe(change.Current)}"
            : $"{path}: already {Describe(change.Current)}, not written"));
        return change;
    }

    // Then the file is indexed and its build is queued: once it was replaced nothing stops them, a cancel included
    private async Task IndexAsync(HeavyToolRequest request, IHeavyToolExecutionContext ctx, string path,
        RasterCrsChange change, IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        // A file as it was has its build already: it gets one only when it has none (the run of a task that was lost
        // after the rename of this file, and before its index, finds it so)
        await indexer.IndexAsync(new TaskFiles(ctx.Ddb, ctx.Dataset, request.OrgSlug, request.DsSlug, [path],
                ctx.BuildQueue, ctx.TaskId, "file with a new coordinate system", OnlyUnbuilt: !change.Changed), progress,
            change.Changed ? CancellationToken.None : ct);
    }

    // The files of the request: normalized, distinct, each a GeoTIFF by its name
    private IReadOnlyList<string> Files(Parameters p) => RasterCrsRequests.NormalizePaths(paths, p.Paths);

    /// <summary>
    /// A coordinate system as the log tells it: the EPSG code and the name, else its WKT, else "none".
    /// </summary>
    public static string Describe(RasterCrsInfo crs)
    {
        if (crs.Epsg is { } code)
            return string.IsNullOrWhiteSpace(crs.Name) ? $"EPSG:{code}" : $"EPSG:{code} ({crs.Name})";
        return string.IsNullOrWhiteSpace(crs.Wkt) ? "none" : string.Join(' ', crs.Wkt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

/// <summary>
/// The end of a task that did not set the coordinate system of every file it was given: the others were done, and the
/// message names each file that was not and why.
/// </summary>
public sealed class RasterCrsFailedException(string message) : Exception(message);
