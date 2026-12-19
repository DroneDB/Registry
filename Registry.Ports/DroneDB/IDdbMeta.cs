using System.Collections.Generic;

namespace Registry.Ports.DroneDB;

/// <summary>
/// Dataset-level metadata and self-description: tag operations, info commands, size and stamp.
/// </summary>
public interface IDdbMeta
{
    IMetaManager Meta { get; }

    Entry GetInfo();

    /// <summary>
    /// The metadata of the files at <paramref name="paths"/> as libddb reads them from the files now, without the hash
    /// and without the index (<see cref="IDdbWrapper.InfoOfFiles"/>): a file libddb cannot parse has no item in the
    /// result, and nothing is written.
    /// </summary>
    /// <param name="paths">Dataset-relative paths of files.</param>
    /// <returns>The entries by the dataset path they were asked for.</returns>
    IReadOnlyDictionary<string, Entry> GetFilesInfo(IReadOnlyList<string> paths);
    Stamp GetStamp();

    /// <summary>
    /// Whether the index has no entries (one aggregate query, no listing).
    /// </summary>
    bool IsEmpty();

    /// <summary>
    /// The state of the index files (database and WAL), read with file stats only: a fingerprint that
    /// changes whenever the index is written and the time of the last write. Null when the index files
    /// cannot be read. <c>GetIndexFingerprint()</c> is its fingerprint.
    /// </summary>
    IndexFileState? GetIndexFileState();

    /// <summary>
    /// Moves the committed changes of the index from its WAL into the database file and empties
    /// the WAL (DDBCheckpoint). Index writes leave their changes in the WAL, so this comes first
    /// whenever the database file is copied or archived. False when another connection kept the
    /// checkpoint from completing: the WAL then still holds part of the data.
    /// </summary>
    bool Checkpoint();
}
