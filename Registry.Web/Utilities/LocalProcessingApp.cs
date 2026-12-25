using System;
using Microsoft.AspNetCore.Http;

namespace Registry.Web.Utilities;

/// <summary>
/// The application for photogrammetry in the browser: static files of the Hub's build, in its <c>websfm</c> folder,
/// served on the origin of the Hub. The one test of "is this a request for it", for the gate, the headers and the 404.
/// </summary>
public static class LocalProcessingApp
{
    private const string Folder = "websfm";

    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// Whether <paramref name="path"/> is the folder of the application or in it. Read as the static files read a path,
    /// not as a route: they drop the leading separators ("//websfm/index.html" serves the file), ignore letter case
    /// where the file system does, and Windows drops the dots and spaces at the end of a name.
    /// </summary>
    public static bool Serves(PathString path)
    {
        var rest = path.Value.AsSpan().TrimStart(Separators);
        var end = rest.IndexOfAny(Separators);
        var first = end < 0 ? rest : rest[..end];
        return first.TrimEnd(". ").Equals(Folder, StringComparison.OrdinalIgnoreCase);
    }
}
