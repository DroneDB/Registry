using System.Collections.Generic;
using Registry.Ports.DroneDB;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.HeavyTasks.Photogrammetry;

/// <summary>
/// What one processing engine makes of the files of a source. The Registry does not decide what an engine can read: it
/// sends every file selected. What is known about an engine (which files are its photos, what the results of an earlier
/// run look like, which files have a special meaning) is here, so that another engine only brings its own.
/// </summary>
public interface IPhotogrammetryEngine
{
    /// <summary>Whether the engine takes the file as a photo of the run.</summary>
    bool IsImage(EntrySummary file);

    /// <summary>
    /// Whether the folder <paramref name="name"/>, with the folders <paramref name="siblings"/> beside it, holds results
    /// of an earlier run of the engine.
    /// </summary>
    bool IsResultFolder(string name, IReadOnlyCollection<string> siblings);

    /// <summary>Whether what the engine makes of the file depends on its first line.</summary>
    bool ReadsFirstLine(EntrySummary file);

    /// <summary>What the engine makes of the file, or null for a file it has nothing to say about.</summary>
    /// <param name="file">The file.</param>
    /// <param name="firstLine">Its first line, for a file of <see cref="ReadsFirstLine"/> that could be read.</param>
    PhotogrammetryFileNote? NoteOf(EntrySummary file, string? firstLine);

    /// <summary>What could make a run over the files <paramref name="sent"/> fail or not do what the user expects.</summary>
    IReadOnlyList<PhotogrammetryNoteDto> Warnings(IReadOnlyList<EntrySummary> sent);
}

/// <summary>What an engine makes of a file.</summary>
/// <param name="Reason">What the user is told.</param>
/// <param name="ExcludedByDefault">Whether the file is left out unless the user wants it.</param>
/// <param name="IsInput">Whether the file is an input of a survey beside its photos: its folder is not only results.</param>
public sealed record PhotogrammetryFileNote(PhotogrammetryNoteDto Reason, bool ExcludedByDefault, bool IsInput);
