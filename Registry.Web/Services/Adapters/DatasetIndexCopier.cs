using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// A copy of the index of a dataset (<c>.ddb/dbase.sqlite</c>) in one database file, for the archive of the whole
/// dataset: what the index holds at one moment, with no write-ahead log beside it, so <c>ddb</c> opens the unzipped
/// folder as it is. The index is never opened here: libddb has its own SQLite, and a second SQLite of the same process
/// that closed the file would drop the locks libddb holds on it. So libddb first folds its write-ahead log into the
/// database file (<see cref="IDdbMeta.Checkpoint"/>); the file and the log written since are copied, and the copy, a
/// file nobody else has, folds that log into itself.
/// <para>
/// Writes to the index go to its log; only a checkpoint writes the database file, and the log starts over only once all
/// of it is in the database file. So a database file that did not change while the file and its log were copied makes,
/// with the log, the index as it was at the end of the copy (a commit still being written is not in it). A database file
/// that changed meanwhile (another checkpoint) may not agree with the log: the copy is refused as the index being busy
/// (503, the client retries), never archived torn.
/// </para>
/// </summary>
public sealed class DatasetIndexCopier
{
    private const string WalSuffix = "-wal";
    private const string SharedMemorySuffix = "-shm";

    private readonly ScratchFileProvider _scratch;
    private readonly IFileSystem _fs;

    public DatasetIndexCopier(ScratchFileProvider scratch, IFileSystem fs)
    {
        _scratch = scratch;
        _fs = fs;
    }

    /// <summary>The path of the index of <paramref name="ddb"/>.</summary>
    public static string IndexPath(IDDB ddb) =>
        Path.Combine(ddb.DatasetFolderPath, IDDB.DatabaseFolderName, IDDB.DatabaseFileName);

    /// <summary>
    /// Copies the index of <paramref name="ddb"/> into a scratch file of the dataset (the same volume), one database
    /// file with no log. The caller disposes it once it is read.
    /// </summary>
    /// <exception cref="DdbBusyException">The database file was written while it was copied.</exception>
    public IndexCopy Copy(IDDB ddb)
    {
        ArgumentNullException.ThrowIfNull(ddb);

        var index = IndexPath(ddb);
        ddb.Checkpoint();

        var copy = _scratch.CreateForDataset(ddb.DatasetFolderPath);
        var copied = false;
        try
        {
            var before = StampOf(index);
            _fs.Copy(index, copy.Path);
            if (_fs.Exists(index + WalSuffix))
                _fs.Copy(index + WalSuffix, copy.Path + WalSuffix);

            if (StampOf(index) != before)
                throw new DdbBusyException("The index of the dataset was written while it was copied; retry shortly");

            FoldLog(copy.Path);
            copied = true;
            return new IndexCopy(copy, before.WrittenUtc);
        }
        finally
        {
            // SQLite removes them when the copy leaves its log; a failure leaves them to this
            _fs.TryDelete(copy.Path + WalSuffix);
            _fs.TryDelete(copy.Path + SharedMemorySuffix);
            if (!copied)
                copy.Dispose();
        }
    }

    // What tells that a checkpoint wrote the database file
    private (long Size, DateTime WrittenUtc) StampOf(string file) =>
        (_fs.GetFileSize(file), _fs.GetLastWriteTime(file).ToUniversalTime());

    // The log copied beside the database file goes into it, and the copy leaves log mode: one file, which ddb opens
    private static void FoldLog(string database)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;";
        command.ExecuteNonQuery();
    }
}

/// <summary>A copy of the index (<see cref="DatasetIndexCopier"/>): its scratch file, deleted on disposal, and when the
/// index it copies was last written (UTC).</summary>
public sealed record IndexCopy(ScratchFile Scratch, DateTime IndexWrittenUtc) : IDisposable
{
    public void Dispose() => Scratch.Dispose();
}
