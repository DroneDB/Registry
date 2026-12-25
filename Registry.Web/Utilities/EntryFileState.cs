using System;
using Registry.Ports;
using Registry.Ports.DroneDB;

namespace Registry.Web.Utilities;

/// <summary>Whether a file on disk is still the one its index entry describes.</summary>
public static class EntryFileState
{
    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Whether the file at <paramref name="localPath"/> still has the size and the write time <paramref name="entry"/>
    /// was indexed with: libddb's own rule to trust a stored hash.
    /// </summary>
    public static bool IsAsIndexed(IFileSystem fs, EntrySummary entry, string localPath) =>
        fs.GetFileSize(localPath) == entry.Size &&
        SameModifiedTime(entry.ModifiedTime, fs.GetLastWriteTime(localPath).ToUniversalTime());

    // libddb gives the time of an entry in whole seconds, though its index keeps fractions: a whole-second time matches
    // the file's time truncated to the second, so another file of that size written in the same second matches too. A
    // time with a fraction is compared with it
    private static bool SameModifiedTime(DateTime indexedUtc, DateTime fileUtc)
    {
        var indexed = (indexedUtc - Epoch).TotalSeconds;
        var file = (fileUtc - Epoch).TotalSeconds;
        return Math.Abs(indexed - file) < 0.001 ||
               (indexed == Math.Floor(indexed) && Math.Floor(file) == indexed);
    }
}
