using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Processing;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// The preview of a photogrammetry run: what of a selection would be sent, what the engine makes of it and what could go
/// wrong. It asks for the same access as the run, reads the index and the first lines of a few text files, and never
/// calls a processing node.
/// </summary>
public sealed class PhotogrammetryPreviewService(
    IHeavyToolRegistry registry,
    TaskSubmission submission,
    ProcessingNodeResolver nodes,
    NodeOdxNodeRegistry configuredNodes,
    UserNodeAccess userNodes,
    IAuthManager authManager,
    DatasetPathPolicy paths,
    IPhotogrammetryEngine engine,
    IFileSystem fs)
{
    /// <summary>The most items of one answer.</summary>
    public const int MaxItems = 500;

    // What is read of a text file to find its first line
    private const int MaxHeadBytes = 4096;

    private static readonly PhotogrammetryNoteDto EarlierResults = new("earlier-results", "Results of an earlier run");

    private static readonly PhotogrammetryNoteDto NestedDataset =
        new("nested-dataset", "A dataset inside this one is not sent");

    /// <summary>The preview of <paramref name="request"/> for the dataset.</summary>
    /// <exception cref="ArgumentException">The selection is malformed, or a path or the folder is not in the dataset.</exception>
    /// <exception cref="BadRequestException">The request has no body, or the node is refused.</exception>
    /// <exception cref="ForbiddenException">The current user may not run photogrammetry on the dataset.</exception>
    /// <exception cref="NotFoundException">There is no such dataset or node.</exception>
    public async Task<PhotogrammetryPreviewDto> PreviewAsync(string orgSlug, string dsSlug,
        PhotogrammetryPreviewRequestDto? request, CancellationToken ct = default)
    {
        var tool = registry.Resolve(HeavyToolIds.Photogrammetry, null)
                   ?? throw new BadRequestException($"Tool '{HeavyToolIds.Photogrammetry}' is not available");
        var dataset = await submission.AuthorizeAsync(orgSlug, dsSlug, tool, ct);
        if (request == null)
            throw new BadRequestException("Request body is required");

        var selection = PhotogrammetrySelection.Of(paths, request.Paths, request.Exclude);
        var folder = request.Folder == null ? null : paths.NormalizeFolder(request.Folder);

        var maxImages = await MaxImagesAsync(orgSlug, request.NodeId, ct);

        var ddb = dataset.Ddb;
        var listing = PhotogrammetrySourceResolver.ListingOf(ddb, selection);
        if (folder != null && !listing.IsFolder(folder))
            throw new ArgumentException($"The folder '{folder}' does not exist in the dataset.");

        var review = new PhotogrammetryReview(listing, engine, file => FirstLineOf(ddb, file));
        if (request.Exclude == null)
            selection = selection.Without(review.DefaultExclude(selection));

        var items = Level(listing, selection, folder)
            .Select(path => Item(listing, selection, review, path))
            .OrderBy(item => TypeOrder(item.Type))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Path, StringComparer.Ordinal)
            .ToList();

        var sent = PhotogrammetrySourceResolver.FilesOf(listing, selection);
        var images = sent.Count(engine.IsImage);

        var warnings = engine.Warnings(sent).ToList();
        if (images > maxImages)
            warnings.Add(new PhotogrammetryNoteDto("too-many-images",
                NodeSentences.TooManyImages(images, maxImages.Value)));

        return new PhotogrammetryPreviewDto(
            selection.Paths, selection.Exclude, folder,
            Listed(items), Math.Max(0, items.Count - MaxItems),
            new PhotogrammetryTotalsDto(sent.Count, images, sent.Sum(f => Math.Max(0, f.Size))),
            maxImages, warnings);
    }

    private static int TypeOrder(string type) => type switch
    {
        "folder" => 0,
        "dataset" => 1,
        _ => 2
    };

    // The first items up to the most of an answer, in their order: one with a reason is never the one left out for one
    // without
    private static List<PhotogrammetryItemDto> Listed(List<PhotogrammetryItemDto> items) =>
        items.Count <= MaxItems
            ? items
            : [.. items.Index().OrderBy(i => i.Item.Reason == null).Take(MaxItems).OrderBy(i => i.Index).Select(i => i.Item)];

    // The most images the node of the request takes, as far as the Hub knows without asking it. A request that names no
    // node where none is configured has no limit to show (the submit says what is missing)
    private async Task<int?> MaxImagesAsync(string orgSlug, string? nodeId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(nodeId) && configuredNodes.ServerTokenNodes.Count == 0)
            return null;

        var node = await nodes.ResolveAsync(orgSlug, nodeId, NodeUse.Submit, ct,
            userNodesAllowed: await userNodes.RolesAllowedAsync(),
            requesterId: (await authManager.GetCurrentUser())?.Id);
        return NodeImageLimit.Of(null, node.Endpoint);
    }

    // The paths of the level listed: the content of the folder asked for; at the top, the content of the source when it
    // is one folder, else what is selected. What is selected inside another selected folder is not a source of its own
    private static IEnumerable<string> Level(PhotogrammetryListing listing, PhotogrammetrySelection selection,
        string? folder)
    {
        if (folder != null)
            return listing.ChildrenOf(folder).Where(path => InView(selection, path));

        var sources = selection.Paths.Where(path => !selection.IsInsideListed(path)).ToList();
        return sources is [var only] && listing.IsFolder(only) ? listing.ChildrenOf(only) : sources;
    }

    // Selected, or on the way to something selected
    private static bool InView(PhotogrammetrySelection selection, string path) =>
        selection.Covers(path) || selection.Paths.Any(p => p.StartsWith(path + "/", StringComparison.Ordinal));

    private PhotogrammetryItemDto Item(PhotogrammetryListing listing, PhotogrammetrySelection selection,
        PhotogrammetryReview review, string path)
    {
        var name = PhotogrammetryListing.NameOf(path);
        var entry = listing.Entry(path);

        if (entry?.Type == EntryType.DroneDB)
            return new PhotogrammetryItemDto(path, name, "dataset", 0, 0, 0, "not-sent", false, NestedDataset);

        if (entry != null && !listing.IsFolder(path))
            return new PhotogrammetryItemDto(path, name, "file", 1, engine.IsImage(entry) ? 1 : 0,
                Math.Max(0, entry.Size), selection.Sends(path) ? "included" : "excluded", false,
                review.NoteOf(entry)?.Reason);

        int files = 0, images = 0, sent = 0;
        long size = 0;
        foreach (var file in listing.FilesUnder(path).Where(f => selection.Covers(f.Path)))
        {
            files++;
            images += engine.IsImage(file) ? 1 : 0;
            sent += selection.Sends(file.Path) ? 1 : 0;
            size += Math.Max(0, file.Size);
        }

        var state = files == 0
            ? selection.Sends(path) ? "included" : "excluded"
            : sent == files ? "included" : sent == 0 ? "excluded" : "partial";

        return new PhotogrammetryItemDto(path, name, "folder", files, images, size, state,
            listing.ChildrenOf(path).Any(child => InView(selection, child)),
            review.IsResults(path) ? EarlierResults : null);
    }

    private string? FirstLineOf(IDDB ddb, EntrySummary file)
    {
        try
        {
            using var stream = fs.OpenRead(ddb.GetLocalPath(file.Path));
            var head = new byte[MaxHeadBytes];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            using var reader = new StreamReader(new MemoryStream(head, 0, read));
            return reader.ReadLine();
        }
        // A file that cannot be read has no first line: the engine then judges it as it would any other text
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
