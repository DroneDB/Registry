using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Registry.Web.Services.Import;

/// <summary>
/// The guard of a body read as it arrives, which the timeout of an HTTP client does not cover: a server that keeps the
/// connection open and sends nothing would hold its reader for good.
/// </summary>
public static class StallGuard
{
    /// <summary>Reads the next chunk of <paramref name="source"/>, for at most <paramref name="limit"/>.</summary>
    /// <returns>The bytes read; 0 at the end.</returns>
    /// <exception cref="TimeoutException">No data came in <paramref name="limit"/>.</exception>
    public static async ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer, TimeSpan limit, TimeProvider time,
        CancellationToken ct)
    {
        using var stall = new CancellationTokenSource(limit, time);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);
        try
        {
            return await source.ReadAsync(buffer, readCts.Token);
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("The download stalled (no data received).");
        }
    }
}
