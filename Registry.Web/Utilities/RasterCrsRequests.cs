using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities;

/// <summary>
/// The rules of a request about the coordinate system of GeoTIFF files, the one place the task tool and the preview and
/// suggestions endpoints share: which entries are eligible (a <c>.tif</c>, <c>.tiff</c> or <c>.cog</c> file that is a
/// raster, an image or a panorama: a file without a coordinate system is indexed as a plain image), how many files a
/// request names (<see cref="MaxPaths"/>), how long the coordinate system text may be (<see cref="MaxCrsLength"/>), what
/// is a 400 and what is a 404, and how a refusal of libddb becomes one. Whether the text is a coordinate system a raster
/// can have is libddb's to say (<see cref="CheckText"/>).
/// </summary>
public static class RasterCrsRequests
{
    /// <summary>The most files one request names.</summary>
    public const int MaxPaths = 100;

    /// <summary>The longest coordinate system text, in characters: it is the argument of a process.</summary>
    public const int MaxCrsLength = 16_384;

    /// <summary>The name of the request member that carries the coordinate system.</summary>
    public const string CrsField = "crs";

    private static readonly string[] Extensions = [".tif", ".tiff", ".cog"];

    private static readonly EntryType[] Types = [EntryType.GeoRaster, EntryType.Image, EntryType.Panorama];

    /// <summary>
    /// The normalized, distinct paths of a request (the same path twice is one file; the paths of a dataset tell letter
    /// case apart, so a path that differs only in letter case is another file), in the order the request gave them, each
    /// with the extension of a GeoTIFF.
    /// </summary>
    /// <param name="policy">The path rule of libddb.</param>
    /// <param name="requested">The paths as the request has them.</param>
    /// <exception cref="BadRequestException">There is no path or more than <see cref="MaxPaths"/>, a path breaks the rule
    /// of dataset paths, or a file is not a GeoTIFF by its name.</exception>
    public static IReadOnlyList<string> NormalizePaths(DatasetPathPolicy policy, IReadOnlyList<string?>? requested)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (requested is not { Count: > 0 })
            throw new InvalidFieldException("paths", "paths must name at least one file.");
        if (requested.Count > MaxPaths)
            throw new InvalidFieldException("paths", $"paths can name at most {MaxPaths} files.");

        var files = requested.Select(p => policy.Normalize(p, "path"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var file in files.Where(f => !HasGeoTiffExtension(f)))
            throw new BadRequestException(
                $"'{file}' is not a GeoTIFF: only .tif, .tiff and .cog files can be given a coordinate system.");
        return files;
    }

    /// <summary>The coordinate system text of a request that must have one, without a change.</summary>
    /// <exception cref="BadRequestException">The text is absent, blank or longer than <see cref="MaxCrsLength"/>.</exception>
    public static string RequireCrs(string? crs) =>
        OptionalCrs(crs) ?? throw new InvalidFieldException(CrsField, "crs is required.");

    /// <summary>The coordinate system text of a request that may leave it out: null when it is absent.</summary>
    /// <exception cref="BadRequestException">The text is blank or longer than <see cref="MaxCrsLength"/>.</exception>
    public static string? OptionalCrs(string? crs)
    {
        if (crs == null)
            return null;
        if (string.IsNullOrWhiteSpace(crs))
            throw new InvalidFieldException(CrsField, "crs must not be empty.");
        if (crs.Length > MaxCrsLength)
            throw new InvalidFieldException(CrsField, $"crs can have at most {MaxCrsLength} characters.");
        return crs;
    }

    /// <summary>
    /// Checks the entries of <paramref name="paths"/> in the index of the dataset: each must be indexed and be a raster,
    /// an image or a panorama.
    /// </summary>
    /// <exception cref="NotFoundException">A path is not in the index.</exception>
    /// <exception cref="BadRequestException">An entry is of a type that has no coordinate system to set (a photo with a
    /// position, a JPEG 2000 file, a folder).</exception>
    public static void RequireEligible(IDDB ddb, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(ddb);
        foreach (var path in paths)
        {
            var entry = DatasetEntryLookup.Require(ddb, path);
            if (!Types.Contains(entry.Type))
                throw new BadRequestException(
                    $"'{path}' cannot be given a coordinate system: only rasters and images can.");
        }
    }

    /// <summary>
    /// Asks libddb whether <paramref name="crs"/> is a coordinate system a raster can have, before any file is read: a
    /// preview of no file.
    /// </summary>
    /// <exception cref="BadRequestException">libddb refuses the text; its message says why.</exception>
    public static void CheckText(IDDB ddb, string crs) => Ask(() => ddb.PreviewRasterCrs([], crs));

    /// <summary>
    /// Runs a call of libddb about the coordinate system of rasters, and turns its refusals into the answers of the
    /// API: a text it refuses is a 400 at the field, a path that is not indexed is a 404. Any other failure goes on as it is.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="withText">Whether the call is given a coordinate system text: only then is a refusal about the text.</param>
    public static T Ask<T>(Func<T> call, bool withText = true)
    {
        try
        {
            return call();
        }
        catch (DdbInvalidArgumentsException ex) when (withText)
        {
            throw new InvalidFieldException(CrsField, ex.Message);
        }
        catch (DdbNotFoundException ex)
        {
            throw new NotFoundException(ex.Message, ex);
        }
    }

    private static bool HasGeoTiffExtension(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
