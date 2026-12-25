using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Ports;

/// <summary>Where an upload identified by its <c>X-Upload-Id</c> is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UploadReceiptState
{
    /// <summary>The upload runs: its body is being received or added to the dataset.</summary>
    Receiving,

    /// <summary>
    /// The upload runs, its body on disk. Registry 3.0.0 wrote it; later versions stay <see cref="Receiving"/> until the
    /// upload is settled, and read a receipt left in it (an upgrade during an upload) as running.
    /// </summary>
    Committing,

    /// <summary>The upload is in the dataset.</summary>
    Done,

    /// <summary>The upload was refused or failed; sending it again will not help unless the cause changes.</summary>
    Failed
}

/// <summary>The outcome of an upload, kept so a client that lost the response can ask for it.</summary>
/// <param name="State">Where the upload is.</param>
/// <param name="Results">The per-file results once <see cref="UploadReceiptState.Done"/> (one for a single-file upload).</param>
/// <param name="Status">HTTP status of the failure when <see cref="UploadReceiptState.Failed"/>.</param>
/// <param name="Error">Message of the failure.</param>
/// <param name="UpdatedUtc">Last change.</param>
public sealed record UploadReceipt(UploadReceiptState State, IReadOnlyList<UploadPartResultDto>? Results,
    int? Status, string? Error, DateTime UpdatedUtc);

/// <summary>The upload a receipt is of: its dataset and the client's id.</summary>
/// <param name="OrgSlug">The organization of the dataset.</param>
/// <param name="DsSlug">The dataset.</param>
/// <param name="UploadId">The client's id of the upload.</param>
public readonly record struct UploadReceiptKey(string OrgSlug, string DsSlug, string UploadId);

/// <summary>
/// The receipts of the uploads that carry a client id, kept in the registry database: the request that runs an upload
/// claims its id (one request at a time), holds it while it runs and records its outcome; a client that lost the answer
/// reads it. A receipt is read for <c>UploadSettings.ReceiptHours</c> after its last change. A receipt of a request that
/// stopped without ending it (a restart, a crash) is let go when its hold runs out.
/// </summary>
public interface IUploadReceiptStore
{
    /// <summary>
    /// Starts the receipt of <paramref name="key"/> as <see cref="UploadReceiptState.Receiving"/>, held by the caller, unless
    /// a receipt of the id is done or held by a request that still runs: then that receipt, and nothing changes. A failed
    /// receipt, one past its lifetime and one whose request stopped are taken. Two callers never both take one id.
    /// </summary>
    /// <returns>Null when the caller holds the receipt now; otherwise the receipt that stays.</returns>
    Task<UploadReceipt?> ClaimAsync(UploadReceiptKey key, CancellationToken ct = default);

    /// <summary>
    /// Records <paramref name="state"/> of the upload (held while it is Receiving or Committing). A done receipt is final:
    /// no other state replaces it (a request may still be about to record its failure when the index write it stopped
    /// waiting for completes the upload).
    /// </summary>
    Task SetAsync(UploadReceiptKey key, UploadReceiptState state, IReadOnlyList<UploadPartResultDto>? results = null,
        int? status = null, string? error = null, CancellationToken ct = default);

    /// <summary>Extends the hold of a receipt that is Receiving or Committing; false when there is none.</summary>
    Task<bool> RenewAsync(UploadReceiptKey key, CancellationToken ct = default);

    /// <summary>Forgets the receipt of <paramref name="key"/>.</summary>
    Task RemoveAsync(UploadReceiptKey key, CancellationToken ct = default);

    /// <summary>The receipt of <paramref name="key"/>, or null when there is none, it is past its lifetime or its request stopped.</summary>
    Task<UploadReceipt?> GetAsync(UploadReceiptKey key, CancellationToken ct = default);

    /// <summary>Deletes the receipts past their lifetime that no request holds; returns how many.</summary>
    Task<int> RemoveExpiredAsync(CancellationToken ct = default);
}
