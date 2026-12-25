using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The files of the datasets that a request is about to replace or remove, in this process. An upload commit holds the
/// path of a file while it compares and replaces it, a move, a copy and a transfer hold what they move away or replace,
/// and a delete holds a path while it removes the file and its entry: the check of the content of a file and its
/// replacement are one step. An upload does not hold its paths while it waits for the index. Paths compare without regard
/// to letter case, as the names of a dataset do; a folder path does not hold the files in it.
/// </summary>
internal static class DatasetFileLocks
{
    private static readonly KeyedAsyncLock Locks = new();

    /// <summary>Waits for the files at <paramref name="paths"/> of <paramref name="dataset"/>; disposing releases them.</summary>
    public static Task<IDisposable> AcquireAsync(Guid dataset, IEnumerable<string> paths, CancellationToken ct = default) =>
        AcquireAsync(paths.Select(path => (dataset, path)), ct);

    /// <summary>Waits for files of more than one dataset at once (all taken in one order, so no two callers block each other).</summary>
    public static Task<IDisposable> AcquireAsync(IEnumerable<(Guid Dataset, string Path)> files, CancellationToken ct = default) =>
        Locks.AcquireAsync(files.Select(f => $"{f.Dataset:N}/{f.Path.ToUpperInvariant()}"), ct);
}
