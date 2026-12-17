using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The personal tokens of the users for the shared-token nodes of the configuration, as the database holds them: the one
/// place that reads and writes them. The routes that manage a user's own tokens and the resolver that serves a task both use
/// it, on the web host and on the host that runs a task, so it needs a database context and nothing else. A row is found by
/// the user and the id of the node as the configuration spells it (<see cref="UserNodeCredential.ConfigNodeId"/>): callers
/// pass that spelling, never the one a request typed.
/// </summary>
public sealed class UserNodeCredentialStore
{
    private readonly RegistryContext _db;

    /// <summary>Initializes the store over a database context.</summary>
    public UserNodeCredentialStore(RegistryContext db) => _db = db;

    /// <summary>
    /// The credential of the user for the node, or null. Not tracked unless <paramref name="tracking"/> (a change loads it that way).
    /// </summary>
    public async Task<UserNodeCredential?> FindAsync(string userId, string configNodeId, CancellationToken ct,
        bool tracking = false)
    {
        IQueryable<UserNodeCredential> rows = _db.UserNodeCredentials;
        if (!tracking)
            rows = rows.AsNoTracking();

        var row = await rows.FirstOrDefaultAsync(c => c.UserId == userId && c.ConfigNodeId == configNodeId, ct);
        // The database may compare without regard to letter case: the row must be this user's and this node's, as spelled
        return row != null && string.Equals(row.UserId, userId, StringComparison.Ordinal) &&
               string.Equals(row.ConfigNodeId, configNodeId, StringComparison.Ordinal)
            ? row
            : null;
    }

    /// <summary>All the credentials of the user (one query on the user's key).</summary>
    public async Task<List<UserNodeCredential>> ListAsync(string userId, CancellationToken ct) =>
        await _db.UserNodeCredentials.AsNoTracking().Where(c => c.UserId == userId).ToListAsync(ct);

    /// <summary>Stages a new credential: <see cref="SaveAsync"/> writes it.</summary>
    public void Add(UserNodeCredential row) => _db.UserNodeCredentials.Add(row);

    /// <summary>
    /// Writes the credential this store loaded for a change (<see cref="FindAsync"/> with tracking) or was given
    /// (<see cref="Add"/>). A change that read a version that is no longer the stored one, and a first save that another
    /// request of the same user made first, write nothing.
    /// </summary>
    /// <returns>True when the credential was written, false when it changed (or appeared) since it was read.</returns>
    public async Task<bool> SaveAsync(UserNodeCredential row)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException ex) when (UniqueKeyViolation.Is(ex))
        {
            _db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Removes the credential of the user for the node; false when there was none.</summary>
    public async Task<bool> DeleteAsync(string userId, string configNodeId, CancellationToken ct) =>
        await _db.UserNodeCredentials.Where(c => c.UserId == userId && c.ConfigNodeId == configNodeId)
            .ExecuteDeleteAsync(ct) > 0;

    /// <summary>
    /// Removes every credential of the user, for the deletion of the user (the tokens are theirs alone); how many there were.
    /// Static: the deletion of a user works on the context it already holds, in the same unit of work as the rest of it.
    /// </summary>
    /// <param name="db">The context the deletion of the user works on.</param>
    /// <param name="userId">The user being deleted.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<int> DeleteAllOfAsync(RegistryContext db, string userId, CancellationToken ct = default)
    {
        var rows = await db.UserNodeCredentials.Where(c => c.UserId == userId).ToListAsync(ct);
        db.UserNodeCredentials.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    /// <summary>
    /// Writes the result of a check (a test, a task that completed) to the credential, only when it is still at
    /// <paramref name="readVersion"/>, the version the check was made against: a token the user replaced since describes
    /// another token than the one that was checked, and the result is dropped. The write does not change the version.
    /// </summary>
    /// <param name="userId">The user the token belongs to.</param>
    /// <param name="configNodeId">The node, as the configuration spells its id.</param>
    /// <param name="readVersion">The version the credential had when it was read for the check.</param>
    /// <param name="verified">Whether the node answered as a node to the token.</param>
    /// <param name="error">The sentence that says why not, null when verified.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the result was written, false when the credential changed or is gone.</returns>
    public async Task<bool> WriteVerificationAsync(string userId, string configNodeId, int readVersion, bool verified,
        string? error, CancellationToken ct)
    {
        var verifiedAt = verified ? (DateTime?)DateTime.UtcNow : null;
        var message = verified ? null : error;
        var updated = await _db.UserNodeCredentials
            .Where(c => c.UserId == userId && c.ConfigNodeId == configNodeId && c.Version == readVersion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.VerifiedAtUtc, verifiedAt)
                .SetProperty(c => c.VerifyError, message), ct);
        return updated > 0;
    }
}
