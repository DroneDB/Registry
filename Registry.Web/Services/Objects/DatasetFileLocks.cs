using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The files of the datasets that a request is about to replace or remove, in this process. An upload commit holds the
/// path of each of its files from the checks until the index has it, and a move, a copy and a transfer hold what they
/// move away or replace: the check of the content of a file and its replacement are one step. A delete replaces nothing
/// and does not wait. Paths compare without regard to letter case, as the names of a dataset do; a folder path does not
/// hold the files in it.
/// </summary>
internal static class DatasetFileLocks
{
    private static readonly KeyedAsyncLock Locks = new();

    // The paths whose index write outlasted its request (and how many such writes each has)
    private static readonly Dictionary<string, int> Pending = new(StringComparer.Ordinal);
    private static readonly Lock PendingGate = new();

    /// <summary>Waits for the files at <paramref name="paths"/> of <paramref name="dataset"/>; disposing releases them.</summary>
    public static Task<IDisposable> AcquireAsync(Guid dataset, IEnumerable<string> paths, CancellationToken ct = default) =>
        AcquireAsync(paths.Select(path => (dataset, path)), ct);

    /// <summary>Waits for files of more than one dataset at once (all taken in one order, so no two callers block each other).</summary>
    public static Task<IDisposable> AcquireAsync(IEnumerable<(Guid Dataset, string Path)> files, CancellationToken ct = default) =>
        Locks.AcquireAsync(files.Select(f => Key(f.Dataset, f.Path)), ct);

    /// <summary>
    /// Records that the index does not yet tell what is at <paramref name="path"/>: its write is still running after the
    /// request that wrote the file stopped waiting. Dispose the mark when the outcome of the write is known.
    /// </summary>
    public static IDisposable MarkIndexPending(Guid dataset, string path)
    {
        var key = Key(dataset, path);
        lock (PendingGate)
            Pending[key] = Pending.GetValueOrDefault(key) + 1;
        return new Mark(key);
    }

    /// <summary>Whether an index write of <paramref name="path"/> is still running (<see cref="MarkIndexPending"/>).</summary>
    public static bool IsIndexPending(Guid dataset, string path)
    {
        lock (PendingGate)
            return Pending.ContainsKey(Key(dataset, path));
    }

    private static string Key(Guid dataset, string path) => $"{dataset:N}/{path.ToUpperInvariant()}";

    private sealed class Mark(string key) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            lock (PendingGate)
            {
                if (_done)
                    return;

                _done = true;
                if (--Pending[key] == 0)
                    Pending.Remove(key);
            }
        }
    }
}
