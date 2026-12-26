using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The file a read request renders (thumbnails, tiles, raster analysis): read access first (an anonymous
/// caller learns nothing about paths), then the path (libddb's rule, no wildcard, an existing entry that is
/// not a folder: 400 otherwise), for a thumbnail the type's rule (libddb: some types have none, 404), then the
/// file a renderer reads (its build artifact from libddb's manifest, or the entry itself). A missing artifact is
/// a 404 "not available yet", decided before any response cache, so deleting an artifact invalidates what was
/// served from it; when the build of the entry failed (<see cref="IBuildStatusService"/>), the 404 has
/// <c>noRetry</c>, as no build is going to make the artifact, while one that is queued, running or waiting stays
/// retryable.
/// </summary>
public sealed class RenderSources
{
    private readonly IDatasetAccessResolver _access;
    private readonly IBuildArtifactResolver _artifacts;
    private readonly IBuildStatusService _buildStatus;
    private readonly IFileSystem _fs;
    private readonly ILogger<RenderSources> _logger;

    public RenderSources(IDatasetAccessResolver access, IBuildArtifactResolver artifacts,
        IBuildStatusService buildStatus, IFileSystem fs, ILogger<RenderSources> logger)
    {
        _access = access;
        _artifacts = artifacts;
        _buildStatus = buildStatus;
        _fs = fs;
        _logger = logger;
    }

    /// <summary>The dataset's index, after checking read access (the dataset thumbnail).</summary>
    public async Task<IDDB> OpenReadableAsync(string orgSlug, string dsSlug, CancellationToken ct = default) =>
        (await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct)).Ddb;

    /// <summary>The entry at <paramref name="path"/> and the file a renderer reads for it.</summary>
    /// <exception cref="InvalidDatasetPathException">The path is not a dataset path (a missing one is empty).</exception>
    /// <exception cref="BadRequestException">A wildcard, no such entry, or a folder.</exception>
    /// <exception cref="NotFoundException">The build artifact a renderer reads does not exist yet (with
    /// <see cref="RegistryException.NoRetry"/> when the build failed).</exception>
    public Task<RenderSource> ResolveAsync(string orgSlug, string dsSlug, string? path,
        CancellationToken ct = default) =>
        ResolveAsync(orgSlug, dsSlug, path, thumbnail: false, ct);

    private async Task<RenderSource> ResolveAsync(string orgSlug, string dsSlug, string? path, bool thumbnail,
        CancellationToken ct)
    {
        // A render names an entry: no path is the empty path (400 with the path rule's message)
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, path ?? string.Empty, ct);
        var normalized = access.Path!;

        if (normalized.Contains('*') || normalized.Contains('?'))
            throw new BadRequestException("Wildcards or empty paths are not supported");

        var entry = access.Entry ?? throw new BadRequestException($"Invalid path: '{normalized}'");

        // Every caller reads the file content (thumbnails, tiles, raster operations)
        if (entry.Type == EntryType.Directory)
            throw new BadRequestException($"'{normalized}' is a folder");

        // libddb's rule, before any native work: a type without a thumbnail has nothing a renderer could open
        if (thumbnail && !_artifacts.HasThumbnail(entry.Type))
            throw new NotFoundException($"'{normalized}' has no thumbnail ({entry.Type} entries have none)");

        // A video has a thumbnail only when it carries a cover picture, which libddb records when it reads the file
        if (thumbnail && entry.Type is EntryType.Video or EntryType.Geovideo && !HasCover(entry))
            throw new NotFoundException($"'{normalized}' has no thumbnail (the video has no cover picture)");

        var sourcePath = await SourceOfAsync(orgSlug, dsSlug, entry, access.Ddb, normalized);
        return new RenderSource(entry, access.Ddb, normalized, sourcePath, VersionOf(access.Ddb, sourcePath));
    }

    /// <summary>
    /// The entry at <paramref name="path"/> and its own file: the source of the raster values (value info, points, areas,
    /// profiles and contours read the file the user uploaded, with its own pixel grid, never the resampled COG of its
    /// build, D-021). Same access and path rules as <see cref="ResolveAsync(string, string, string?, CancellationToken)"/>;
    /// there is no build to wait for.
    /// </summary>
    /// <exception cref="InvalidDatasetPathException">The path is not a dataset path (a missing one is empty).</exception>
    /// <exception cref="BadRequestException">A wildcard, no such entry, or a folder.</exception>
    public async Task<RenderSource> ResolveSourceFileAsync(string orgSlug, string dsSlug, string? path,
        CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, path ?? string.Empty, ct);
        var normalized = access.Path!;

        if (normalized.Contains('*') || normalized.Contains('?'))
            throw new BadRequestException("Wildcards or empty paths are not supported");

        var entry = access.Entry ?? throw new BadRequestException($"Invalid path: '{normalized}'");
        if (entry.Type == EntryType.Directory)
            throw new BadRequestException($"'{normalized}' is a folder");

        return new RenderSource(entry, access.Ddb, normalized, entry.Path);
    }

    // Absent (a video that was not read again since libddb records it) is the same as false
    private static bool HasCover(Entry entry) =>
        entry.Properties is { } properties && properties.TryGetValue("hasCover", out var value) &&
        value.ValueKind == JsonValueKind.True;

    // The write time of the file a renderer reads, 0 when it cannot be read: part of every render cache key and of
    // the validator of a response, since a rebuild rewrites the artifact and keeps the entry hash
    private long VersionOf(IDDB ddb, string sourcePath) =>
        FileVersion.Of(_fs, ddb.GetLocalPath(sourcePath),
            ex => _logger.LogDebug(ex, "Cannot read the write time of '{SourcePath}'", sourcePath));

    /// <summary>
    /// <see cref="ResolveAsync(string, string, string?, CancellationToken)"/> with the version of the rendered file: a rebuild rewrites the artifact
    /// but keeps the entry hash, its write time tells them apart.
    /// </summary>
    public Task<ReadableObject> ResolveReadableAsync(string orgSlug, string dsSlug, string? path,
        CancellationToken ct = default) =>
        ResolveReadableAsync(orgSlug, dsSlug, path, thumbnail: false, ct);

    /// <summary><see cref="ResolveReadableAsync(string, string, string?, CancellationToken)"/> for a thumbnail.</summary>
    /// <exception cref="NotFoundException">The entry's type has no thumbnail, or its artifact does not exist yet.</exception>
    public Task<ReadableObject> ResolveThumbnailAsync(string orgSlug, string dsSlug, string? path,
        CancellationToken ct = default) =>
        ResolveReadableAsync(orgSlug, dsSlug, path, thumbnail: true, ct);

    private async Task<ReadableObject> ResolveReadableAsync(string orgSlug, string dsSlug, string? path,
        bool thumbnail, CancellationToken ct)
    {
        var source = await ResolveAsync(orgSlug, dsSlug, path, thumbnail, ct);

        return new ReadableObject(orgSlug, dsSlug, source.Path, source.Entry.FileHash(), source.SourcePath, source.Ddb,
            source.Version);
    }

    private async Task<string> SourceOfAsync(string orgSlug, string dsSlug, Entry entry, IDDB ddb,
        string requestPath)
    {
        var sourcePath = _artifacts.GetRenderSource(ddb, entry);
        if (sourcePath != null)
            return sourcePath;

        var failed = await _buildStatus.GetStatusAsync(orgSlug, dsSlug, ddb, entry.Path, entry.Type) ==
                     EntryBuildStatuses.Failed;
        _logger.LogInformation("Build artifact for '{OriginalPath}' (hash {Hash}) not available {Why}",
            requestPath, entry.Hash, failed ? "(build failed)" : "yet");
        throw new NotFoundException(failed
            ? $"Processed data for '{requestPath}' is not available: its build failed"
            : $"Processed data for '{requestPath}' is not available yet (its build has not finished)")
        {
            NoRetry = failed
        };
    }
}

/// <summary>
/// The entry of a read request, its index, the normalized request path, the file to read and its version
/// (<see cref="FileVersion"/>: its write time, 0 when unknown).
/// </summary>
public sealed record RenderSource(Entry Entry, IDDB Ddb, string Path, string SourcePath, long Version = 0);
