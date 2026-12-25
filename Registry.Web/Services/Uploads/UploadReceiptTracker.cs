using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Uploads;

/// <summary>
/// The receipt of an upload that carries a client id (out of <c>UploadManager</c>): a client that lost the
/// response asks for the outcome instead of sending the files again. The request that runs the upload holds its receipt
/// and renews the hold until its context is disposed, so the id of a request that stopped (a restart, a crash) is let
/// go. Without a receipt store (a direct construction in a test) no receipt is kept and every method is a no-op.
/// </summary>
public sealed class UploadReceiptTracker
{
    private readonly IUploadReceiptStore? _receipts;
    private readonly ILogger<UploadReceiptTracker> _logger;
    private readonly TimeProvider _time;

    public UploadReceiptTracker(ILogger<UploadReceiptTracker> logger, IUploadReceiptStore? receipts = null,
        TimeProvider? time = null)
    {
        _logger = logger;
        _receipts = receipts;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Starts the receipt of the upload of <paramref name="ctx"/> (<see cref="UploadRequestContext.UploadId"/> set):
    /// an upload already done puts its receipt on the context and returns false (nothing else must be done).
    /// </summary>
    /// <exception cref="RecoverableConflictException">An upload with that id is still running.</exception>
    public async Task<bool> BeginAsync(UploadRequestContext ctx)
    {
        if (ctx.UploadId is not { } uploadId || _receipts == null)
            return true;

        var upload = new UploadReceiptKey(ctx.OrgSlug, ctx.DsSlug, uploadId);
        var receipt = await _receipts.ClaimAsync(upload);
        switch (receipt?.State)
        {
            case UploadReceiptState.Done:
                ctx.Receipt = receipt;
                return false;
            // Recoverable: once the running upload ends, its receipt answers the same request (noRetry stays false)
            case UploadReceiptState.Receiving or UploadReceiptState.Committing:
                throw new RecoverableConflictException($"Upload '{uploadId}' is still in progress");
        }

        ctx.ReceiptHold = new Hold(_receipts, upload, _time, _logger);
        return true;
    }

    /// <summary>
    /// Records <paramref name="state"/> (and the part results of a finished upload) when this request holds the receipt;
    /// a failure to record is logged.
    /// </summary>
    public async Task SetStateAsync(UploadRequestContext ctx, UploadReceiptState state,
        IReadOnlyList<UploadPartResultDto>? results)
    {
        if (ctx.UploadId is not { } uploadId || _receipts is not { } receipts || ctx.ReceiptHold == null)
            return;

        await BestEffort.RunAsync(() => receipts.SetAsync(new UploadReceiptKey(ctx.OrgSlug, ctx.DsSlug, uploadId), state,
                results),
            ex => _logger.LogWarning(ex, "Cannot record upload {UploadId} as {State}", uploadId, state));
    }

    /// <summary>Records that the request failed: a client that went away sends the file again (the attempt is forgotten), any other failure is kept with its status.</summary>
    public async Task FailAsync(UploadRequestContext ctx, Exception cause)
    {
        // Only the request that holds the receipt writes it: a request refused because another one runs the upload
        // (or answered from a done one) leaves that receipt as it is
        if (ctx.UploadId is not { } uploadId || _receipts is not { } receipts || ctx.ReceiptHold == null)
            return;

        var upload = new UploadReceiptKey(ctx.OrgSlug, ctx.DsSlug, uploadId);
        await BestEffort.RunAsync(async () =>
        {
            // A client that went away sends the file again: forget the attempt
            if (ApiExceptionClassifier.IsClientAbort(cause))
            {
                await receipts.RemoveAsync(upload);
                return;
            }

            var d = ApiExceptionClassifier.Classify(cause, authenticated: ctx.User != null);
            await receipts.SetAsync(upload, UploadReceiptState.Failed, status: d.StatusCode, error: d.Message);
        }, ex => _logger.LogWarning(ex, "Cannot record the failure of upload {UploadId}", uploadId));
    }

    /// <summary>
    /// Records <paramref name="results"/> as the outcome of an upload whose request answered before the outcome was known.
    /// An upload that was forgotten meanwhile (its Cancel) stays forgotten: a new upload with its id is not answered from
    /// it. Never throws: a failure to record is logged.
    /// </summary>
    public async Task CompleteLateAsync(UploadRequestContext ctx, IReadOnlyList<UploadPartResultDto> results)
    {
        if (ctx.UploadId is not { } uploadId)
            return;

        await BestEffort.RunAsync(async () =>
        {
            if (await GetAsync(ctx.OrgSlug, ctx.DsSlug, uploadId) != null)
                await SetStateAsync(ctx, UploadReceiptState.Done, results);
        }, ex => _logger.LogWarning(ex, "Cannot complete the receipt of upload {UploadId}", uploadId));
    }

    /// <summary>
    /// Forgets the receipt of <paramref name="uploadId"/>: a new upload that takes an id again (the Hub makes a chunked
    /// upload's id from the file, so the same file sent again has it) must not be answered from the earlier one.
    /// </summary>
    public async Task ForgetAsync(string orgSlug, string dsSlug, string uploadId)
    {
        if (_receipts is not { } receipts)
            return;

        await BestEffort.RunAsync(() => receipts.RemoveAsync(new UploadReceiptKey(orgSlug, dsSlug, uploadId)),
            ex => _logger.LogWarning(ex, "Cannot forget the receipt of upload {UploadId}", uploadId));
    }

    /// <summary>The receipt of upload <paramref name="uploadId"/> of the dataset, or null.</summary>
    public async Task<UploadReceipt?> GetAsync(string orgSlug, string dsSlug, string uploadId) =>
        _receipts == null ? null : await _receipts.GetAsync(new UploadReceiptKey(orgSlug, dsSlug, uploadId));

    /// <summary>
    /// The hold of the request on the receipt it claimed, renewed every <see cref="DatabaseUploadReceiptStore.RenewEvery"/>
    /// until it is disposed (with the context of the request). A renewal that fails is logged; the next one tries again.
    /// </summary>
    private sealed class Hold : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public Hold(IUploadReceiptStore receipts, UploadReceiptKey key, TimeProvider time, ILogger logger) =>
            _ = RenewAsync(receipts, key, time, logger, _stop.Token);

        private static async Task RenewAsync(IUploadReceiptStore receipts, UploadReceiptKey key, TimeProvider time,
            ILogger logger, CancellationToken stop)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(DatabaseUploadReceiptStore.RenewEvery, time, stop);
                    // The upload ended (done, failed, forgotten): nothing is held any more
                    if (!await BestEffort.GetAsync(() => receipts.RenewAsync(key, stop), ex =>
                        {
                            logger.LogWarning(ex, "Cannot renew the receipt of upload {UploadId}", key.UploadId);
                            return true;
                        }, stop))
                        return;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The request ended
            }
        }

        // Cancelled, not disposed: a renewal under way may still read its token (a source without a timer holds nothing)
        public void Dispose() => _stop.Cancel();
    }
}
