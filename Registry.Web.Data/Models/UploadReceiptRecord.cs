using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// The receipt of an upload that carries a client id (<c>X-Upload-Id</c>, or the session of a chunked upload): where it
/// is, and its outcome once it ended. A client that lost the answer of an upload asks for it instead of sending the files
/// again, and a second request with the same id is refused while the first one runs. The row is the one record of that:
/// it is not kept in a cache, which may lose it at any restart. Rows older than the receipt lifetime are deleted by the
/// nightly cleanup and are not read before.
/// </summary>
public class UploadReceiptRecord
{
    /// <summary>The longest <see cref="Error"/> kept; a longer message is cut.</summary>
    public const int ErrorMaxLength = 2048;

    /// <summary>The organization of the dataset (its slug when the upload started). Part of the key.</summary>
    public string OrgSlug { get; set; } = null!;

    /// <summary>The dataset (its slug when the upload started). Part of the key.</summary>
    public string DsSlug { get; set; } = null!;

    /// <summary>The client's id of the upload (8 to 64 letters, digits, '-' or '_'). Part of the key.</summary>
    public string UploadId { get; set; } = null!;

    /// <summary>Where the upload is: Receiving, Committing, Done or Failed.</summary>
    public string State { get; set; } = null!;

    /// <summary>The per-file results of a done upload, as JSON; null otherwise.</summary>
    public string? Results { get; set; }

    /// <summary>The HTTP status of a failed upload; null otherwise.</summary>
    public int? Status { get; set; }

    /// <summary>The message of a failed upload; null otherwise.</summary>
    public string? Error { get; set; }

    /// <summary>The last change (UTC).</summary>
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>
    /// Until when the request that runs the upload holds it (UTC), renewed while it runs; null once it ended. An upload
    /// still Receiving or Committing after it is the one of a request that stopped (a restart, a crash): it is unknown
    /// to a reader, and a new request with the id takes it.
    /// </summary>
    public DateTime? LeaseUntilUtc { get; set; }

    /// <summary>Counts the writes of the row. A concurrency token: a request takes the row only as it read it.</summary>
    public int Version { get; set; }
}
