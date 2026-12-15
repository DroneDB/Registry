using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that downloads the points of a point cloud that clip volumes select as a LAZ file
/// (<c>DDBClipPointCloud</c>): the result of the task is the file, which the generic <c>GET /tasks/{id}/result</c> endpoint
/// serves under the name the caller chose. Read access, like the other exports: the caller can download the whole cloud
/// already. The file is as large as the clip, which no request tells before the points are read, so the limit of an export
/// (<see cref="DownloadOptions.MaxExportSizeBytes"/>) is given to libddb, which stops writing at it; it applies to every
/// caller, signed in or not, and not to <see cref="PointCloudClipTool"/>, which only the storage quota limits.
/// </summary>
public sealed class PointCloudClipExportTool(DatasetPathPolicy paths, IOptions<DownloadOptions> downloads)
    : PointCloudClipToolBase<PointCloudClipExportTool.Parameters>(paths)
{
    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null); the volumes are <see cref="ClipVolumes"/>.</summary>
    public sealed record Parameters(string? Path, string? FileName);

    protected override Parameters ReadParams(ToolParameters p) => new(p.Text("path"), p.Text("fileName"));

    protected override string? PathOf(Parameters p) => p.Path;

    private static readonly JsonDocument Schema = SchemaOf(["keep", "boxes"],
        """
        "fileName": { "type": ["string", "null"], "description": "Optional name of the LAZ file." }
        """);

    public override string Id => "pointcloud-clip-export";
    public override string Version => "1";
    public override string Title => "Export clipped point cloud (LAZ)";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Read;
    public override bool ProducesArtifact => true;
    public override string? ResultExtension => "laz";
    public override JsonDocument InputSchema => Schema;

    protected override Task ValidateAsync(HeavyToolRequest request, Parameters p, IHeavyToolValidationContext ctx,
        CancellationToken ct)
    {
        ValidateSource(request, p, ctx);
        return Task.CompletedTask;
    }

    // The size is known only while libddb writes the file: no estimate at the submit
    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters p, IHeavyToolValidationContext ctx) =>
        new(null, QuotaKey: Id, DefaultFileName: FileName(SourceOf(request), p), ContentType: UserContentPolicy.LazMediaType);

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(HeavyToolRequest request, Parameters p,
        IHeavyToolExecutionContext ctx, IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        if (ctx.WorkDir is null)
            throw new InvalidOperationException($"{nameof(PointCloudClipExportTool)} requires a work directory.");

        // Validated at submit; read again on the worker
        var source = SourceOf(request);
        var volumes = VolumesOf(request);
        var fileName = FileName(source, p);
        var outputPath = Path.Combine(ctx.WorkDir, fileName);
        var limit = downloads.Value.MaxExportSizeBytes is { } max ? Math.Max(0, max) : (long?)null;

        // The work folder is the task's own: a file an earlier attempt left there is replaced, never a refusal
        await ClipAsync(ctx, source, outputPath, volumes, overwrite: true, limit, () => TooLarge(limit), progress, ct);

        ct.ThrowIfCancellationRequested();

        var info = new FileInfo(outputPath);
        if (!info.Exists)
            throw new InvalidOperationException("The clip produced no output file.");

        var sha = await FileHash.Sha256Async(outputPath, ct);
        progress.Report(new HeavyToolProgress(1, "done", LogChunk: $"Export complete ({info.Length} bytes)"));

        return new HeavyToolArtifact(
            RelativePath: fileName,
            ContentType: UserContentPolicy.LazMediaType,
            FileName: fileName,
            SizeBytes: info.Length,
            Sha256: sha);
    }

    // The failure of a clip that is larger than the export limit: it says what to do, and has no path of the server
    private static BadRequestException TooLarge(long? limit) => new BadRequestException(
        $"The clipped points are more than the {CommonUtils.GetBytesReadable(limit ?? 0)} export limit. " +
        "Use smaller clip volumes, or download the original file.", noRetry: true);

    /// <summary>
    /// The name of the LAZ file: the name the caller chose (safe, with <c>.laz</c> added), or the name of the point cloud
    /// with <c>_clip</c>. It never ends in <c>.copc.laz</c>, which libddb reads as a COPC and the clip is not one: the
    /// <c>.copc</c> of a name is removed.
    /// </summary>
    private static string FileName(string source, Parameters p)
    {
        var stem = StripSuffix(ToolFileNames.EntryStem(source), ".copc");
        var fallback = $"{stem}_clip{LazExtension}";
        var name = ToolFileNames.Safe(p.FileName, fallback, LazExtension);
        if (!UserContentPolicy.IsCopcFile(name))
            return name;

        // Nothing but dots, spaces and underscores left of the name: the fallback
        var kept = name[..^UserContentPolicy.CopcSuffix.Length];
        return kept.Trim('.', ' ', '_').Length > 0 ? kept + LazExtension : fallback;
    }

    private static string StripSuffix(string name, string suffix) =>
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
}
