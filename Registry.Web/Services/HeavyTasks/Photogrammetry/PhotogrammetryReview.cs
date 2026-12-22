using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Ports.DroneDB;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// What the engine makes of the files and folders of one listing, and what is left out by default. It is made for one
/// request: each first line is read once, and only for a bounded number of files.
/// </summary>
/// <param name="listing">The dataset.</param>
/// <param name="engine">The processing engine.</param>
/// <param name="firstLine">Reads the first line of a file (null when it cannot be read).</param>
public sealed class PhotogrammetryReview(
    PhotogrammetryListing listing,
    IPhotogrammetryEngine engine,
    Func<EntrySummary, string?> firstLine)
{
    /// <summary>The most files whose first line is read.</summary>
    public const int MaxFirstLines = 100;

    private readonly Dictionary<string, PhotogrammetryFileNote?> _notes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _folderNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _results = new(StringComparer.Ordinal);
    private int _linesRead;

    /// <summary>What the engine makes of the file.</summary>
    public PhotogrammetryFileNote? NoteOf(EntrySummary file)
    {
        if (_notes.TryGetValue(file.Path, out var note))
            return note;

        var line = engine.ReadsFirstLine(file) && _linesRead++ < MaxFirstLines ? firstLine(file) : null;
        return _notes[file.Path] = engine.NoteOf(file, line);
    }

    /// <summary>
    /// Whether the folder is the results of an earlier run: a result folder of the engine, or a folder that has one and
    /// no photo or other input of the engine outside its result folders.
    /// </summary>
    public bool IsResults(string folder)
    {
        if (_results.TryGetValue(folder, out var results))
            return results;

        return _results[folder] = IsResultFolder(folder) ||
                                  (listing.ChildrenOf(folder).Any(c => listing.IsFolder(c) && IsResultFolder(c)) &&
                                   !HoldsSurvey(folder));
    }

    /// <summary>
    /// What is left out of <paramref name="selection"/> unless the user wants it: the results of earlier runs at any depth
    /// (the parent of the result folders when it holds nothing else of a survey) and the files the engine would misread.
    /// What is selected itself is never left out.
    /// </summary>
    public IReadOnlyList<string> DefaultExclude(PhotogrammetrySelection selection)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in listing.Folders.Where(IsResultFolder))
        {
            if (selection.IsListed(folder) || !selection.IsInsideListed(folder))
                continue;

            var parent = PhotogrammetryListing.ParentOf(folder);
            excluded.Add(parent.Length > 0 && !selection.IsListed(parent) && selection.IsInsideListed(parent) &&
                         IsResults(parent)
                ? parent
                : folder);
        }

        excluded.RemoveWhere(path => IsLeftOutByAFolder(path, selection, excluded));

        // The files nearest to the root first: the ones whose first line is read when there are too many
        foreach (var file in listing.Files.OrderBy(f => f.Path.Count(c => c == '/')))
            if (!selection.IsListed(file.Path) && selection.IsInsideListed(file.Path) &&
                !IsLeftOutByAFolder(file.Path, selection, excluded) && NoteOf(file) is { ExcludedByDefault: true })
                excluded.Add(file.Path);

        return [.. excluded];
    }

    // Whether the nearest listed folder above the path is one that is left out
    private static bool IsLeftOutByAFolder(string path, PhotogrammetrySelection selection, HashSet<string> excluded)
    {
        while (path.Length > 0)
        {
            path = PhotogrammetryListing.ParentOf(path);
            if (selection.IsListed(path))
                return false;
            if (excluded.Contains(path))
                return true;
        }

        return false;
    }

    private bool IsResultFolder(string folder)
    {
        var parent = PhotogrammetryListing.ParentOf(folder);
        if (!_folderNames.TryGetValue(parent, out var siblings))
            _folderNames[parent] = siblings = listing.FolderNamesIn(parent);
        return engine.IsResultFolder(PhotogrammetryListing.NameOf(folder), siblings);
    }

    // Whether there is a photo or another input of the engine in the folder, outside its result folders
    private bool HoldsSurvey(string folder) => listing.ChildrenOf(folder).Any(child =>
        listing.IsFolder(child)
            ? !IsResultFolder(child) && HoldsSurvey(child)
            : listing.Entry(child) is { } file && PhotogrammetryListing.IsFile(file) &&
              (engine.IsImage(file) || NoteOf(file) is { IsInput: true }));
}
