using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// What the two point cloud clip tools share: the source is the path of the request (the one the deduplication hashes the
/// content of), it must be a point cloud with a built COPC, the volumes are the shared <see cref="ClipVolumes"/>, and the
/// native clip runs on the builds queue with its progress, its cancel and its log. A tool decides where the clip file goes
/// and how large it may be.
/// </summary>
/// <typeparam name="TParams">The parameters of the tool: its <c>path</c> (<see cref="PathOf"/>) and what is its own.</typeparam>
public abstract class PointCloudClipToolBase<TParams>(DatasetPathPolicy paths) : HeavyToolBase<TParams>
    where TParams : class
{
    /// <summary>The phase libddb reports while it reads the points.</summary>
    protected const string ClippingPhase = "clipping";

    /// <summary>The extension of a clip file: a LAZ file, never a COPC (<see cref="UserContentPolicy.IsCopcFile"/>).</summary>
    protected const string LazExtension = ".laz";

    /// <summary>
    /// The JSON schema of the parameters of a clip tool: the optional <c>path</c> (the top-level path of the request is the
    /// source, here it may only repeat it), the volumes (<see cref="ClipVolumes.SchemaProperties"/>), and the members
    /// <paramref name="ownProperties"/> of the tool (a fragment of the <c>properties</c> object).
    /// </summary>
    protected static JsonDocument SchemaOf(IReadOnlyList<string> required, string ownProperties) => JsonDocument.Parse(
        $$"""
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": [{{string.Join(", ", required.Select(member => $"\"{member}\""))}}],
          "properties": {
            "path": { "type": "string", "description": "Entry path of the built point cloud (the top-level path of the request; here it may only repeat it)." },
            {{ClipVolumes.SchemaProperties}},
            {{ownProperties}}
          },
          "additionalProperties": false
        }
        """);

    // The clip reads every point of the COPC and writes a LAZ: it shares the builds queue with the other native work,
    // whose worker count bounds how many run at once
    public override bool RunsNativeBuild => true;

    /// <summary>The path rule of the dataset: the source and the output of a tool are checked against it.</summary>
    protected DatasetPathPolicy Paths => paths;

    /// <summary>The <c>path</c> member of the parameters of <paramref name="p"/>, or null when it is absent.</summary>
    protected abstract string? PathOf(TParams p);

    /// <summary>
    /// The source: the normalized path of the request (<see cref="HeavyToolRequest.Path"/>), the point cloud that is
    /// clipped. A task that declares it as an input gets the rule that its output is never its source.
    /// </summary>
    /// <exception cref="InvalidFieldException">The path is missing, or <c>params.path</c> is another path.</exception>
    protected string SourceOf(HeavyToolRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
            throw new InvalidFieldException("path", "The 'path' of the point cloud is required.");

        return paths.Normalize(request.Path, "path");
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> InputPaths(HeavyToolRequest request) => [SourceOf(request)];

    /// <summary>
    /// Refuses a request that is not for a built point cloud before it is queued: the source path and the volumes are valid
    /// (400, with the member in <c>errors</c>), the entry is in the dataset (404), is a point cloud (400) and has its COPC
    /// (404): the clip reads that file, never a legacy EPT build.
    /// </summary>
    /// <returns>The source and the volumes.</returns>
    protected (string Source, ClipVolumes Volumes) ValidateSource(HeavyToolRequest request, TParams p,
        IHeavyToolValidationContext ctx)
    {
        var source = SourceOf(request);
        // The deduplication hashes the content of the path of the request: another path in the parameters would be
        // clipped without being part of the hash
        if (PathOf(p) is { } own && !string.IsNullOrWhiteSpace(own) &&
            !string.Equals(paths.Normalize(own, "path"), source, StringComparison.Ordinal))
            throw new InvalidFieldException("path", "'params.path' must be the same path as 'path'.");

        var volumes = VolumesOf(request);

        var entry = DatasetEntryLookup.Require(ctx.Ddb, source);
        if (entry.Type != EntryType.PointCloud)
            throw new BadRequestException($"'{source}' is not a point cloud.", noRetry: true);

        DatasetEntryLookup.RequireBuilt(ctx.Ddb.GetBuildArtifacts([source])[0], ArtifactRoles.PointCloudCopc,
            $"Point cloud '{source}' is not built yet: clip it when its build is complete.");

        return (source, volumes);
    }

    /// <summary>The volumes of the request (<see cref="ClipVolumes.Parse"/>).</summary>
    protected static ClipVolumes VolumesOf(HeavyToolRequest request) => ClipVolumes.Parse(new ToolParameters(request.Params));

    /// <summary>
    /// Clips the point cloud <paramref name="source"/> to the LAZ file <paramref name="outputFullPath"/> on the worker's
    /// thread, with the progress and the cancel of the task, and logs what it did: the source, the choice, the number of
    /// boxes, then the points written and the points read. libddb leaves no file when it fails or is canceled.
    /// </summary>
    /// <param name="overwrite">Replace the file at <paramref name="outputFullPath"/> when it exists.</param>
    /// <param name="maxBytes">Stop when the clip file would be larger than this; null for no limit.</param>
    /// <param name="tooLarge">The failure of the task when libddb stopped for <paramref name="maxBytes"/>: it names the
    /// limit in the words of the tool. It carries no inner exception, which would put libddb's message in its place.</param>
    protected async Task<PointCloudClipResult> ClipAsync(IHeavyToolExecutionContext ctx, string source,
        string outputFullPath, ClipVolumes volumes, bool overwrite, long? maxBytes, Func<Exception> tooLarge,
        IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        progress.Report(new HeavyToolProgress(0, ClippingPhase, LogChunk:
            $"Clipping '{source}': keep {volumes.Keep}, match {volumes.Match}, {volumes.Boxes.Count} box(es)"));

        PointCloudClipResult result;
        try
        {
            // A failure is the task's: HeavyTaskJobWrapper records it and ends the log with its message, without server paths
            result = await Task.Run(() => ctx.Ddb.ClipPointCloud(source, outputFullPath,
                volumes.ToOptions(overwrite, maxBytes),
                (fraction, phase) => progress.Report(new HeavyToolProgress(fraction, phase ?? ClippingPhase)), ct), ct);
        }
        catch (DdbInvalidArgumentsException ex) when (ex.Reason == DdbInvalidArgumentsException.Reasons.OutputTooLarge)
        {
            throw tooLarge();
        }

        progress.Report(new HeavyToolProgress(-1, ClippingPhase, LogChunk:
            $"{result.Points} point(s) written, {result.SourcePoints} point(s) read"));
        return result;
    }
}
