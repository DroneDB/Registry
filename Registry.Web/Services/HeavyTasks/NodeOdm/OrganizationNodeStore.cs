using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The nodes the organizations added, as the database holds them: the one place that reads them and the one write that is not
/// a user's edit (the result of a check). The routes that manage the nodes and the resolver that serves a task both use it,
/// on the web host and on the host that runs a task, so it needs a database context and nothing else.
/// </summary>
public sealed partial class OrganizationNodeStore
{
    private const int IdBodyLength = 16;
    private const string IdPrefix = "o_";
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    private readonly RegistryContext _db;

    /// <summary>Initializes the store over a database context.</summary>
    public OrganizationNodeStore(RegistryContext db) => _db = db;

    [GeneratedRegex("^o_[a-z2-7]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    /// <summary>A new node id: <c>o_</c> and 16 random lowercase base32 characters, made here and never taken from a client.</summary>
    public static string NewId()
    {
        Span<byte> random = stackalloc byte[IdBodyLength];
        RandomNumberGenerator.Fill(random);
        Span<char> chars = stackalloc char[IdPrefix.Length + IdBodyLength];
        IdPrefix.CopyTo(chars);
        for (var i = 0; i < IdBodyLength; i++)
            chars[IdPrefix.Length + i] = Base32Alphabet[random[i] & 31];
        return new string(chars);
    }

    /// <summary>Whether <paramref name="nodeId"/> has the form of an id <see cref="NewId"/> makes.</summary>
    public static bool IsNodeId(string? nodeId) => nodeId != null && IdPattern().IsMatch(nodeId);

    /// <summary>The nodes of the organization in the order the pickers show them: oldest first, then by id. One query on the organization's index.</summary>
    public async Task<List<OrganizationProcessingNode>> ListAsync(string orgSlug, CancellationToken ct) =>
        await _db.OrganizationProcessingNodes.AsNoTracking()
            .Where(n => n.OrgSlug == orgSlug)
            .OrderBy(n => n.CreatedAtUtc).ThenBy(n => n.NodeId)
            .ToListAsync(ct);

    /// <summary>
    /// The nodes of several organizations in one query, in the order of <see cref="ListAsync"/> within each organization:
    /// what a list of the organizations a user may copy nodes from needs.
    /// </summary>
    public async Task<List<OrganizationProcessingNode>> ListOfAsync(IReadOnlyCollection<string> orgSlugs, CancellationToken ct) =>
        orgSlugs.Count == 0
            ? []
            : await _db.OrganizationProcessingNodes.AsNoTracking()
                .Where(n => orgSlugs.Contains(n.OrgSlug))
                .OrderBy(n => n.OrgSlug).ThenBy(n => n.CreatedAtUtc).ThenBy(n => n.NodeId)
                .ToListAsync(ct);

    /// <summary>How many nodes the organization has.</summary>
    public Task<int> CountAsync(string orgSlug, CancellationToken ct) =>
        _db.OrganizationProcessingNodes.CountAsync(n => n.OrgSlug == orgSlug, ct);

    /// <summary>
    /// The node of the organization with this id, or null: an id that is unknown, deleted or another organization's gives the
    /// same null, so no caller can tell which. Not tracked unless <paramref name="tracking"/> (an edit loads it that way).
    /// </summary>
    public async Task<OrganizationProcessingNode?> FindAsync(string orgSlug, string? nodeId, CancellationToken ct,
        bool tracking = false)
    {
        // An id of another form is no id of ours; the database is not asked, and its collation never decides
        if (!IsNodeId(nodeId))
            return null;

        IQueryable<OrganizationProcessingNode> rows = _db.OrganizationProcessingNodes;
        if (!tracking)
            rows = rows.AsNoTracking();

        var row = await rows.FirstOrDefaultAsync(n => n.OrgSlug == orgSlug && n.NodeId == nodeId, ct);
        return row != null && string.Equals(row.OrgSlug, orgSlug, StringComparison.Ordinal) &&
               string.Equals(row.NodeId, nodeId, StringComparison.Ordinal)
            ? row
            : null;
    }

    /// <summary>Whether another node of the organization has this title (as <see cref="OrganizationProcessingNode.TitleKeyOf"/> compares).</summary>
    /// <param name="exceptNodeId">The node being edited, which does not clash with itself; null on a create.</param>
    public Task<bool> TitleTakenAsync(string orgSlug, string titleKey, string? exceptNodeId, CancellationToken ct) =>
        _db.OrganizationProcessingNodes.AnyAsync(
            n => n.OrgSlug == orgSlug && n.TitleKey == titleKey && n.NodeId != exceptNodeId, ct);

    /// <summary>Stages a new node: <see cref="SaveAsync"/> writes it.</summary>
    public void Add(OrganizationProcessingNode row) => _db.OrganizationProcessingNodes.Add(row);

    /// <summary>
    /// Writes the changes made to the nodes this store loaded for an edit (<see cref="FindAsync"/> with tracking) and the nodes
    /// it was given (<see cref="Add"/>). A change that read a version that is no longer the stored one writes nothing.
    /// </summary>
    /// <param name="row">The node being written: forgotten again when the write is refused for its title.</param>
    /// <returns>How the write ended.</returns>
    public async Task<NodeSave> SaveAsync(OrganizationProcessingNode row)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return NodeSave.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            return NodeSave.Stale;
        }
        catch (DbUpdateException ex) when (UniqueKeyViolation.Is(ex))
        {
            // Another administrator took the title between the check and the write
            _db.Entry(row).State = EntityState.Detached;
            return NodeSave.TitleTaken;
        }
    }

    /// <summary>Removes the node; false when there was none (another administrator removed it first).</summary>
    public async Task<bool> DeleteAsync(string orgSlug, string nodeId, CancellationToken ct) =>
        await _db.OrganizationProcessingNodes.Where(n => n.OrgSlug == orgSlug && n.NodeId == nodeId)
            .ExecuteDeleteAsync(ct) > 0;

    /// <summary>
    /// Writes the result of a check (a test, a task that completed) to the node, only when the node is still at
    /// <paramref name="readVersion"/>, the version the check was made against: a row an admin changed since describes another
    /// URL or token than the one that was checked, and the result is dropped. The write does not change the version.
    /// </summary>
    /// <param name="orgSlug">The organization of the node.</param>
    /// <param name="nodeId">The node.</param>
    /// <param name="readVersion">The version the node had when it was read for the check.</param>
    /// <param name="verified">Whether the node answered as a node to its token.</param>
    /// <param name="error">The sentence that says why not, null when verified.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the result was written, false when the node changed or is gone.</returns>
    public async Task<bool> WriteVerificationAsync(string orgSlug, string nodeId, int readVersion, bool verified,
        string? error, CancellationToken ct)
    {
        var verifiedAt = verified ? (DateTime?)DateTime.UtcNow : null;
        var message = verified ? null : error;
        var updated = await _db.OrganizationProcessingNodes
            .Where(n => n.OrgSlug == orgSlug && n.NodeId == nodeId && n.Version == readVersion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.VerifiedAtUtc, verifiedAt)
                .SetProperty(n => n.VerifyError, message), ct);
        return updated > 0;
    }
}

/// <summary>How the write of a node ended (<see cref="OrganizationNodeStore.SaveAsync"/>).</summary>
public enum NodeSave
{
    /// <summary>The node was written.</summary>
    Saved,

    /// <summary>The node was changed by someone else since it was read: nothing was written.</summary>
    Stale,

    /// <summary>The organization has another node with the title: nothing was written.</summary>
    TitleTaken
}
