using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>The files a run sends to its node.</summary>
/// <param name="Files">Every file, sorted as the index lists them.</param>
/// <param name="ImageCount">How many of them the engine takes as photos.</param>
/// <param name="ImageBytes">The size of those photos.</param>
public sealed record PhotogrammetrySource(IReadOnlyList<EntrySummary> Files, int ImageCount, long ImageBytes);

/// <summary>
/// The one place that lists the files of a source: the submit check, the estimate, the run and the preview of a
/// photogrammetry task ask it, so what is shown is what is sent.
/// </summary>
public sealed class PhotogrammetrySourceResolver(DatasetPathPolicy paths, IPhotogrammetryEngine engine,
    IFileSystem fs)
{
    private const int MaxNamedPaths = 10;

    /// <summary>Every file the selection sends, once.</summary>
    /// <exception cref="ArgumentException">A selected path is not in the dataset.</exception>
    public PhotogrammetrySource Resolve(IDDB ddb, PhotogrammetrySelection selection)
    {
        var files = FilesOf(ListingOf(ddb, selection), selection);
        var images = files.Where(engine.IsImage).ToList();
        return new PhotogrammetrySource(files, images.Count, BytesOf(images));
    }

    /// <summary>
    /// The images of a request that names a folder (null: <paramref name="requestPath"/>) or a list of images instead of
    /// a selection: only entries indexed as images, and nothing else is sent.
    /// </summary>
    public PhotogrammetrySource Resolve(IDDB ddb, string? folder, IReadOnlyList<string>? images, string? requestPath)
    {
        var entries = images is { Count: > 0 }
            ? images.Select(p => ddb.GetEntry(paths.Normalize(p))).OfType<Entry>()
            : ddb.Find(EntryQuery.OfTypes(paths.NormalizeFolder(folder ?? requestPath), EntryType.Image,
                EntryType.GeoImage));

        List<EntrySummary> files = [.. entries.Where(e => e.Type is EntryType.Image or EntryType.GeoImage)];
        return new PhotogrammetrySource(files, files.Count, BytesOf(files));
    }

    /// <summary>The files of the source on disk.</summary>
    /// <exception cref="InvalidOperationException">A file of the index is not there. It is named by its dataset path: the
    /// path on the server is nobody's business.</exception>
    public IReadOnlyList<string> LocalFiles(IDDB ddb, PhotogrammetrySource source) =>
    [
        .. source.Files.Select(file =>
        {
            var local = ddb.GetLocalPath(file.Path);
            return fs.Exists(local)
                ? local
                : throw new InvalidOperationException($"The file '{file.Path}' is missing from the dataset storage.");
        })
    ];

    /// <summary>The listing of the dataset, once every selected path is known to be in it.</summary>
    /// <exception cref="ArgumentException">A selected path is not in the dataset.</exception>
    public static PhotogrammetryListing ListingOf(IDDB ddb, PhotogrammetrySelection selection)
    {
        var listing = PhotogrammetryListing.Read(ddb);

        var missing = selection.Paths.Where(p => !listing.Exists(p)).ToList();
        if (missing.Count > 0)
            throw new ArgumentException(
                "The following paths do not exist in the dataset: " +
                string.Join(", ", missing.Take(MaxNamedPaths).Select(p => $"'{p}'")) +
                (missing.Count > MaxNamedPaths ? $" and {missing.Count - MaxNamedPaths} more" : string.Empty));

        return listing;
    }

    /// <summary>The files of <paramref name="listing"/> the selection sends.</summary>
    public static IReadOnlyList<EntrySummary> FilesOf(PhotogrammetryListing listing, PhotogrammetrySelection selection) =>
        [.. listing.Files.Where(f => selection.Sends(f.Path))];

    private static long BytesOf(IEnumerable<EntrySummary> files) => files.Sum(e => Math.Max(0, e.Size));
}
