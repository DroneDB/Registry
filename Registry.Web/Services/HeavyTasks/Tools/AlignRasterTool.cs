using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that aligns a source GeoTIFF to a reference GeoTIFF and indexes
/// the output in the dataset. CPU-bound (GDAL); offloaded from the request thread.
/// Mutates the dataset in place (re-indexes the aligned output) – no downloadable
/// artifact is produced. The caller (frontend) is responsible for submitting a
/// separate "build" task for the output file after this task succeeds.
/// </summary>
public sealed class AlignRasterTool(DatasetPathPolicy paths, IFileSystem fs) : HeavyToolBase<AlignRasterTool.Parameters>
{
    /// <summary>
    /// How libddb begins the text of an alignment the two rasters do not allow (too few of the matches agree on one
    /// transform, too little overlap, a transform that resizes or turns the source, no data to match). libddb 2.16.2
    /// returns that refusal as an invalid argument (<see cref="Registry.Ports.DroneDB.DdbInvalidArgumentsException"/>);
    /// an earlier libddb gave it no code of its own, so this is the one place that reads it.
    /// </summary>
    internal const string RefusalPrefix = "Alignment failed: ";

    // The alignment by libddb. A refusal of the rasters is the refusal of the input (a 400, noRetry): the task fails with
    // libddb's reason as before, and the server logs it as a client error, one line without a stack, not as its own fault
    private static async Task<string> AlignAsync(IHeavyToolExecutionContext ctx, string sourcePath, string referencePath,
        string outputPath, string mode, bool replacing, CancellationToken ct)
    {
        try
        {
            return await Task.Run(
                () => ctx.Ddb.AlignRaster(sourcePath, referencePath, outputPath, mode, overwrite: replacing), ct);
        }
        // libddb 2.16.2 refuses what the rasters cannot support as an invalid argument, with its reason
        catch (Registry.Ports.DroneDB.DdbInvalidArgumentsException ex)
        {
            throw new BadRequestException(ex.Message, noRetry: true, ex);
        }
        // An earlier libddb: the port raises its error as an InvalidOperationException around its DdbException
        catch (InvalidOperationException ex) when (RefusalOf(ex) is { } refusal)
        {
            throw new BadRequestException(refusal, noRetry: true, ex);
        }
    }

    /// <summary>libddb's refusal of an alignment in <paramref name="ex"/> or its causes; null for any other failure.</summary>
    internal static string? RefusalOf(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
            if (current is Registry.Ports.DroneDB.DdbException &&
                current.Message.StartsWith(RefusalPrefix, StringComparison.Ordinal))
                return current.Message;
        return null;
    }

    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null).</summary>
    public sealed record Parameters(string? SourcePath, string? ReferencePath, string? OutputPath, string? Mode,
        bool? Overwrite);

    /// <summary>Job parameter that keeps the alignment report of the attempt that wrote the output (<see cref="PublishedOutputMarker"/>).</summary>
    public const string ResultParameter = "alignResult";

    protected override Parameters ReadParams(ToolParameters p) => new(
        p.Text("sourcePath"),
        p.Text("referencePath"),
        p.Text("outputPath"),
        p.Text("mode"),
        p.Flag("overwrite"));


    private static readonly JsonDocument Schema = JsonDocument.Parse(
        """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["sourcePath", "referencePath", "outputPath"],
          "properties": {
            "sourcePath":    { "type": "string", "description": "Dataset-relative path of the GeoTIFF to align." },
            "referencePath": { "type": "string", "description": "Dataset-relative path of the reference GeoTIFF." },
            "outputPath":    { "type": "string", "description": "Dataset-relative path for the aligned output (a lossless GeoTIFF in the source projection and grid)." },
            "mode":          { "type": "string", "enum": ["similarity", "translation"], "default": "similarity",
                               "description": "Alignment mode: similarity (4-DOF) or translation (2-DOF, fast)." },
            "overwrite":     { "type": "boolean", "default": false,
                               "description": "Replace the output file when it exists (without it, an existing output is refused with 409)." }
          },
          "additionalProperties": false
        }
        """);

    public override string Id => "align-raster";
    public override string Version => "1";
    public override string Title => "Align GeoTIFF to reference";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;
    public override bool ProducesArtifact => false;
    public override bool RunsNativeBuild => true;

    /// <inheritdoc />
    public override bool AddsDatasetFiles => true;
    public override JsonDocument InputSchema => Schema;

    protected override Task ValidateAsync(HeavyToolRequest request, Parameters args,
        IHeavyToolValidationContext ctx, CancellationToken ct)
    {
        var sourcePath = args.SourcePath;
        var referencePath = args.ReferencePath;
        var outputPath = args.OutputPath;

        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("sourcePath is required.");
        if (string.IsNullOrWhiteSpace(referencePath))
            throw new ArgumentException("referencePath is required.");
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("outputPath is required.");

        sourcePath = paths.Normalize(sourcePath, "source path");
        referencePath = paths.Normalize(referencePath, "reference path");
        outputPath = paths.Normalize(outputPath, "output path");

        // Native validation (CRS, overlap, type compatibility)
        ValidateNative(ctx, sourcePath, referencePath);

        DatasetOutputWrite.CheckAtSubmit(ctx, fs, outputPath, Overwrite(args, ctx));

        return Task.CompletedTask;
    }

    // An absent overwrite is false, except in a task queued before the overwrite rule, which replaced its output
    private static bool Overwrite(Parameters args, IHeavyToolValidationContext ctx) =>
        args.Overwrite ?? ctx.QueuedBeforeOverwriteRule;

    private static void ValidateNative(IHeavyToolValidationContext ctx, string sourcePath, string referencePath)
    {
        var validationJson = ctx.Ddb.ValidateAlignRaster(sourcePath, referencePath);
        if (string.IsNullOrWhiteSpace(validationJson)) return;

        try
        {
            using var doc = JsonDocument.Parse(validationJson);
            if (doc.RootElement.TryGetProperty("ok", out var okEl) &&
                okEl.ValueKind == JsonValueKind.False)
            {
                var errors = ReadErrors(doc.RootElement);
                throw new ArgumentException(
                    errors.Length > 0
                        ? $"Alignment not possible: {string.Join("; ", errors)}"
                        : "Alignment validation failed.");
            }
        }
        catch (JsonException)
        {
            // If native output is not parseable, defer to execution phase.
        }
    }

    protected override IReadOnlyList<string> InputPaths(Parameters p) =>
    [
        .. new[] { (Path: p.SourcePath, Subject: "source path"), (Path: p.ReferencePath, Subject: "reference path") }
            .Where(x => !string.IsNullOrWhiteSpace(x.Path))
            .Select(x => paths.Normalize(x.Path, x.Subject))
    ];

    protected override IReadOnlyList<string> OutputPaths(Parameters p) =>
        string.IsNullOrWhiteSpace(p.OutputPath) ? [] : [paths.Normalize(p.OutputPath, "output path")];

    protected override string? Label(Parameters p) =>
        string.IsNullOrWhiteSpace(p.OutputPath) ? null : "\u2192 " + paths.Normalize(p.OutputPath, "output path");

    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters args, IHeavyToolValidationContext ctx)
    {
        long? estimate = null;
        try
        {
            var sourcePath = args.SourcePath;
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                var entry = ctx.Ddb.GetEntry(sourcePath);
                if (entry is { Size: > 0 }) estimate = entry.Size;
            }
        }
        catch
        {
            // best-effort estimate
        }

        return new HeavyToolPlan(estimate, QuotaKey: "align-raster",
            DefaultFileName: null, ContentType: null, ReplacedBytes: ReplacedBytesAtSubmit(args, ctx));
    }

    // Of the estimate, what the owner's use counts already for the file the output replaces
    private long ReplacedBytesAtSubmit(Parameters args, IHeavyToolValidationContext ctx) =>
        OutputPaths(args) is [var output] ? DatasetOutputWrite.ReplacedBytesAtSubmit(ctx, output, Overwrite(args, ctx)) : 0;

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(
        HeavyToolRequest request,
        Parameters args,
        IHeavyToolExecutionContext ctx,
        IProgress<HeavyToolProgress> progress,
        CancellationToken ct)
    {
        // Validated at submit; normalized again on the worker (a job enqueued by an older version)
        var sourcePath = paths.Normalize(args.SourcePath, "source path");
        var referencePath = paths.Normalize(args.ReferencePath, "reference path");
        var outputPath = paths.Normalize(args.OutputPath, "output path");
        var mode = args.Mode ?? "similarity";

        // libddb replaces an existing output only when asked (DDBAlignRasterEx), in one rename once the aligned file is
        // complete: a failed run leaves it as it was. Its alignment cannot be cancelled: a replace is indexed whatever a
        // cancel says, and the cancel is honoured once it is indexed
        string? resultJson = null;
        var output = await DatasetOutputWrite.RunAsync(ctx, fs,
            new DatasetOutputRequest(outputPath, Overwrite(args, ctx))
            {
                Started = resolved => new HeavyToolProgress(-1, "aligning",
                    LogChunk: $"Aligning '{sourcePath}' → '{resolved}' (mode: {mode})")
            },
            async (target, token) =>
            {
                resultJson = await AlignAsync(ctx, sourcePath, referencePath, target.Path, mode, target.Replacing, token);

                // The owner of the organization must have room for the growth of the output: the task fails with the 507
                // text. An output that replaced a file is never deleted (a rollback never deletes a path that existed
                // before the task): it stays, and it is indexed so that the entry describes the file
                await WorkerStorageQuota.EnsureToolOutputFitsAsync(ctx, request.OrgSlug, target.Path, [target.FullPath],
                    target.ReplacedBytes, target.Replacing, progress, target.AfterWrite(token));
            }, progress, ct);
        outputPath = output.Path;

        string compact;
        if (output.ByEarlierAttempt)
        {
            // The report of the attempt that wrote the output
            compact = ctx.Hangfire?.Connection?.GetJobParameter(ctx.TaskId, ResultParameter) ?? "{}";
        }
        else
        {
            // Emit compact (single-line) JSON so the log tail delivers it as a single
            // entry that the frontend can JSON.parse after stripping the timestamp prefix.
            using (var doc = JsonDocument.Parse(resultJson!))
                compact = JsonSerializer.Serialize(doc);
            ctx.Hangfire?.Connection?.SetJobParameter(ctx.TaskId, ResultParameter, compact);
        }

        progress.Report(new HeavyToolProgress(-1, "indexing", LogChunk: "Indexing aligned output"));
        ctx.Ddb.AddRaw(outputPath);

        // A cancel that came while a replace ran stops the task now that the entry describes the file
        if (output.Replaced)
            ct.ThrowIfCancellationRequested();

        progress.Report(new HeavyToolProgress(1, "done", LogChunk: compact));
        return null;
    }

    private static string[] ReadErrors(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errEl) || errEl.ValueKind != JsonValueKind.Array)
            return [];

        return
        [
            .. from item in errEl.EnumerateArray()
            where item.ValueKind == JsonValueKind.String
            select item.GetString()
            into s
            where !string.IsNullOrWhiteSpace(s)
            select s!
        ];
    }

}