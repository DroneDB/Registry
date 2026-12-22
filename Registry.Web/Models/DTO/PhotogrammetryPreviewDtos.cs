using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>
/// Request body for <c>POST tasks/photogrammetry/preview</c>: what a run would take as its source.
/// </summary>
public class PhotogrammetryPreviewRequestDto
{
    /// <summary>The files and folders selected, as dataset paths ("" = the whole dataset).</summary>
    public List<string?>? Paths { get; set; }

    /// <summary>
    /// The files and folders of the selection that are left out; null applies the defaults of the processing engine,
    /// an empty list leaves nothing out.
    /// </summary>
    public List<string?>? Exclude { get; set; }

    /// <summary>The folder whose content is listed; null for the top level of the selection.</summary>
    public string? Folder { get; set; }

    /// <summary>The processing node the run would go to (null: the default one).</summary>
    public string? NodeId { get; set; }
}

/// <summary>What a run would send: the items of one level of the selection, the totals and the warnings.</summary>
/// <param name="Paths">The selection, normalized.</param>
/// <param name="Exclude">What is left out of it, normalized: the defaults of the engine when the request had none.</param>
/// <param name="Folder">The folder listed; null for the top level.</param>
/// <param name="Items">The folders, then the nested datasets, then the files, each by name; at most 500, and those
/// with a reason are kept when there are more.</param>
/// <param name="MoreItems">How many items of the level are not in <paramref name="Items"/>.</param>
/// <param name="Totals">What is sent, of the whole selection.</param>
/// <param name="MaxImages">The most images the node takes in one task, when it is known without asking it.</param>
/// <param name="Warnings">What could make the run fail; none of them refuses it.</param>
public sealed record PhotogrammetryPreviewDto(
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Exclude,
    string? Folder,
    IReadOnlyList<PhotogrammetryItemDto> Items,
    int MoreItems,
    PhotogrammetryTotalsDto Totals,
    int? MaxImages,
    IReadOnlyList<PhotogrammetryNoteDto> Warnings);

/// <summary>A file, folder or nested dataset of the selection.</summary>
/// <param name="Path">The dataset path.</param>
/// <param name="Name">The last segment of the path.</param>
/// <param name="Type"><c>folder</c>, <c>file</c> or <c>dataset</c>.</param>
/// <param name="Files">The files of the item that are in the selection, sent or not.</param>
/// <param name="Images">Of those files, the ones the engine takes as photos.</param>
/// <param name="Size">The size of those files in bytes.</param>
/// <param name="State"><c>included</c>, <c>excluded</c>, <c>partial</c> or <c>not-sent</c>.</param>
/// <param name="HasChildren">Whether the folder has content to list.</param>
/// <param name="Reason">What the engine would make of the item, or why it is not sent; null when there is nothing to say.</param>
public sealed record PhotogrammetryItemDto(
    string Path,
    string Name,
    string Type,
    int Files,
    int Images,
    long Size,
    string State,
    bool HasChildren,
    PhotogrammetryNoteDto? Reason);

/// <summary>How much is sent.</summary>
/// <param name="Files">The files.</param>
/// <param name="Images">Of those, the photos.</param>
/// <param name="Size">Their size in bytes.</param>
public sealed record PhotogrammetryTotalsDto(int Files, int Images, long Size);

/// <summary>A reason or a warning: a stable code and the sentence shown to the user.</summary>
/// <param name="Code">The code.</param>
/// <param name="Text">The sentence.</param>
public sealed record PhotogrammetryNoteDto(string Code, string Text);
