using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Objects;

/// <summary>
/// What the coordinate system of GeoTIFF files is, and what it would be: the preview of a coordinate system for the
/// files, and the suggestions for the files that have none. The shape of the request and which entries are eligible are
/// <see cref="RasterCrsRequests"/>'s (the task that sets the coordinate system asks the same); the maps, the footprints
/// and the evidence are libddb's, passed through as the JSON it writes. Both start a process for the files and read no
/// pixel, so both need the right to edit the dataset, as the task does.
/// </summary>
public sealed class RasterCrsService(IDatasetAccessResolver access, DatasetPathPolicy paths, INativeWorkGate gate)
{
    /// <summary>
    /// libddb's preview of <paramref name="request"/>: for each file its coordinate system and, when the request has one,
    /// where the file would be with it.
    /// </summary>
    /// <returns>libddb's JSON document.</returns>
    /// <exception cref="BadRequestException">The request has no body, no file or too many, a file that is not a GeoTIFF or
    /// not a raster, or a coordinate system text that is too long or that libddb refuses.</exception>
    /// <exception cref="ForbiddenException">The current user may not edit the dataset.</exception>
    /// <exception cref="NotFoundException">There is no such dataset, or a file is not in it.</exception>
    public async Task<string> PreviewAsync(string orgSlug, string dsSlug, RasterCrsPreviewRequestDto? request,
        CancellationToken ct = default)
    {
        var dataset = await access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.EntryEdit, ct: ct);
        if (request == null)
            throw new BadRequestException("Request body is required");

        var files = RasterCrsRequests.NormalizePaths(paths, request.Paths);
        var crs = RasterCrsRequests.OptionalCrs(request.Crs);
        RasterCrsRequests.RequireEligible(dataset.Ddb, files);

        return await gate.RunAsync(NativeLane.Heavy,
            () => RasterCrsRequests.Ask(() => dataset.Ddb.PreviewRasterCrs(files, crs)), ct);
    }

    /// <summary>
    /// libddb's suggestions of <paramref name="request"/>: for each file the coordinate systems it may have, with the
    /// evidence of each, from this dataset only.
    /// </summary>
    /// <returns>libddb's JSON document.</returns>
    /// <exception cref="BadRequestException">The request has no body, no file or too many, or a file that is not a
    /// GeoTIFF or not a raster.</exception>
    /// <exception cref="ForbiddenException">The current user may not edit the dataset.</exception>
    /// <exception cref="NotFoundException">There is no such dataset, or a file is not in it.</exception>
    public async Task<string> SuggestAsync(string orgSlug, string dsSlug, RasterCrsSuggestionsRequestDto? request,
        CancellationToken ct = default)
    {
        var dataset = await access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.EntryEdit, ct: ct);
        if (request == null)
            throw new BadRequestException("Request body is required");

        var files = RasterCrsRequests.NormalizePaths(paths, request.Paths);
        RasterCrsRequests.RequireEligible(dataset.Ddb, files);

        return await gate.RunAsync(NativeLane.Heavy,
            () => RasterCrsRequests.Ask(() => dataset.Ddb.SuggestRasterCrs(files), withText: false), ct);
    }
}
