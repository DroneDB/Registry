using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Registry.Ports.DroneDB;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// What NodeODX (OpenDroneMap) makes of the files of a source, as observed on a node: photos (georeferenced rasters and
/// textures are used as photos too) and text files, which it takes as the ground control file unless they are
/// <c>geo.txt</c> or <c>image_groups.txt</c>; with several of them the first name in alphabetical order wins. Files of
/// other types are accepted and ignored.
/// </summary>
public sealed partial class NodeOdxPhotogrammetryEngine : IPhotogrammetryEngine
{
    // The name OpenDroneMap documents for the ground control file: it is one whatever it starts with
    private const string ControlFile = "gcp_list.txt";
    private const string GeolocationFile = "geo.txt";
    private const string ImageGroupsFile = "image_groups.txt";

    // The folders of a result bundle
    private static readonly HashSet<string> ResultFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "odm_texturing", "odm_texturing_25d", "odm_orthophoto", "odm_dem", "odm_georeferencing", "odm_report",
        "odm_meshing", "odm_filterpoints", "opensfm", "entwine_pointcloud",
        // The mesh and its textures that the photogrammetry in the browser publishes (the folder above it has any name)
        "websfm_model"
    };

    // A name other software uses too: a result only beside the odm_ folders of a bundle
    private const string TilesFolder = "3d_tiles";

    /// <inheritdoc />
    public bool IsImage(EntrySummary file) =>
        file.Type is EntryType.Image or EntryType.GeoImage or EntryType.Panorama or EntryType.GeoPanorama ||
        IsGeoreferencedTiff(file);

    /// <inheritdoc />
    public bool IsResultFolder(string name, IReadOnlyCollection<string> siblings) =>
        ResultFolders.Contains(name) ||
        (name.Equals(TilesFolder, StringComparison.OrdinalIgnoreCase) && siblings.Any(sibling =>
            sibling.StartsWith("odm_", StringComparison.OrdinalIgnoreCase) && ResultFolders.Contains(sibling)));

    /// <inheritdoc />
    public bool ReadsFirstLine(EntrySummary file) => IsTakenAsControlFile(file) && !IsNamed(file, ControlFile);

    /// <inheritdoc />
    public PhotogrammetryFileNote? NoteOf(EntrySummary file, string? firstLine)
    {
        if (IsGeoreferencedTiff(file))
            return new PhotogrammetryFileNote(
                new PhotogrammetryNoteDto("raster-as-photo", "NodeODX would use it as a photo"),
                ExcludedByDefault: true, IsInput: false);

        if (IsNamed(file, GeolocationFile))
            return Input("geolocation", "Positions of the photos");

        if (IsNamed(file, ImageGroupsFile))
            return Input("image-groups", "Groups of photos");

        if (!IsTakenAsControlFile(file))
            return null;

        // A ground control file starts with the projection of its coordinates; any other text makes the run fail
        return IsNamed(file, ControlFile) || (firstLine != null && Projection().IsMatch(firstLine.Trim()))
            ? Input("gcp", "Ground control points")
            : new PhotogrammetryFileNote(
                new PhotogrammetryNoteDto("read-as-gcp", "NodeODX would read it as ground control points"),
                ExcludedByDefault: true, IsInput: false);
    }

    /// <inheritdoc />
    public IReadOnlyList<PhotogrammetryNoteDto> Warnings(IReadOnlyList<EntrySummary> sent)
    {
        var warnings = new List<PhotogrammetryNoteDto>();

        var images = sent.Count(IsImage);
        if (images == 0)
            warnings.Add(new PhotogrammetryNoteDto("no-images",
                "No images found in the source. The run will probably fail."));
        else if (images == 1)
            warnings.Add(new PhotogrammetryNoteDto("one-image",
                "Only one image found in the source. The run will probably fail."));

        var controlFiles = sent.Where(IsTakenAsControlFile)
            .OrderBy(file => Path.GetFileName(file.Path), StringComparer.Ordinal)
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .ToList();
        if (controlFiles.Count > 1)
            warnings.Add(new PhotogrammetryNoteDto("several-gcp-files",
                $"Several text files could be the ground control file. NodeODX takes {controlFiles[0].Path}."));

        return warnings;
    }

    private static PhotogrammetryFileNote Input(string code, string text) =>
        new(new PhotogrammetryNoteDto(code, text), ExcludedByDefault: false, IsInput: true);

    private static bool IsTakenAsControlFile(EntrySummary file) =>
        Path.GetExtension(file.Path).Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
        !IsNamed(file, GeolocationFile) && !IsNamed(file, ImageGroupsFile);

    private static bool IsNamed(EntrySummary file, string name) =>
        Path.GetFileName(file.Path).Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool IsGeoreferencedTiff(EntrySummary file) =>
        file.Type == EntryType.GeoRaster &&
        (file.Path.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
         file.Path.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase));

    // "EPSG:32632", a PROJ string, "WGS84 UTM 32N"
    [GeneratedRegex(@"^(EPSG:\s*\d+(\+\d+)?|\+(proj|init)=\S+.*|WGS84\s+UTM\s+\d{1,2}\s*[NS])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Projection();
}
