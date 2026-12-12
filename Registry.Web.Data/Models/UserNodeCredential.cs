using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// One user's token for a shared-token node of the configuration (a node whose URL is the operator's and whose token is each
/// user's own), stored encrypted. Removed with the user. A row whose node the operator took out of the configuration is
/// listed nowhere and used by nothing.
/// </summary>
public class UserNodeCredential
{
    /// <summary>The user the token belongs to (<c>AspNetUsers.Id</c>; no foreign key, the identity store is another database). Part of the key.</summary>
    public string UserId { get; set; } = null!;

    /// <summary>The id of the shared-token node in the configuration. Part of the key.</summary>
    public string ConfigNodeId { get; set; } = null!;

    /// <summary>The token, encrypted. Never leaves the server, as plain text or as ciphertext.</summary>
    public string ProtectedToken { get; set; } = null!;

    /// <summary>When the token was first stored (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the token was last stored (UTC).</summary>
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>When the node last answered as a NodeODX node to this token (UTC); null while it has not.</summary>
    public DateTime? VerifiedAtUtc { get; set; }

    /// <summary>The sentence that says why the token is not verified; null when it is.</summary>
    public string? VerifyError { get; set; }

    /// <summary>
    /// Counts the times the token was stored (1 for the first). A concurrency token: a verification of an older token does
    /// not mark a newer one. A verification does not change it.
    /// </summary>
    public int Version { get; set; }
}
