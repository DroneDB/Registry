using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Exceptions;
using Registry.Web.Models;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>What a node is going to be used for, which decides what the resolver checks and what it decrypts.</summary>
public enum NodeUse
{
    /// <summary>
    /// A submit, or the check a worker makes before it runs: the node may be used, so a node whose token the last check found
    /// rejected is refused, and no token is decrypted (nothing is dialed).
    /// </summary>
    Submit,

    /// <summary>The run of a task: as <see cref="Submit"/>, and the token is decrypted, once, for the run.</summary>
    Run,

    /// <summary>
    /// A request made to look at the node (its options, its status, a test): the token is decrypted, and a node whose token
    /// was rejected is not refused, since these are how a user finds out that it is fixed.
    /// </summary>
    Request
}

/// <summary>A node a caller may use, listed in the order the pickers show them.</summary>
/// <param name="Id">The id the node is addressed by.</param>
/// <param name="Source">Where it comes from (<see cref="NodeSources"/>).</param>
/// <param name="Title">The name shown to the user.</param>
/// <param name="DisplayHost">The host of an organization's node; null for the others.</param>
public sealed record UsableNode(string Id, string Source, string Title, string? DisplayHost);

/// <summary>
/// A node the resolver found: what to dial, and what the task record keeps of it.
/// </summary>
/// <param name="Id">The canonical id: the configured one in its own letter case, or the id of the stored node.</param>
/// <param name="Source">Where the node comes from (<see cref="NodeSources"/>).</param>
/// <param name="Title">The name shown to the user.</param>
/// <param name="DisplayHost">The host of an organization's node; null for a configured one (a shared-token node shows its
/// title alone, as a configured node does).</param>
/// <param name="Endpoint">The address to dial. Its token is set only for the uses that decrypt it
/// (<see cref="NodeUse"/>); it never leaves the server and is not kept by anything but the call that holds it.</param>
/// <param name="Version">The version of an organization's node, or of the credential of a shared-token node, at the moment it
/// was read, for the check result that is written back only if it did not change; null for a configured server-token node.</param>
/// <param name="Url">The URL of an organization's node, after the rules of the Hub; null for a configured node.</param>
public sealed record ResolvedNode(string Id, string Source, string Title, string? DisplayHost,
    NodeOdxEndpoint Endpoint, int? Version, NodeUrl? Url = null)
{
    /// <summary>What the record of a task keeps of the node.</summary>
    public TaskNode Record => new(Id, Source, TaskNode.FitLabel(Title), DisplayHost);
}

/// <summary>
/// Answers "which endpoint and token do I dial for this organization and this node id": the one place the nodes a task can run
/// on are found, on the web host and on the host that runs a task alike (it needs no user and no request, only the settings
/// and the database). The nodes a caller may use, in order, are the server-token nodes the operator configured, in their
/// configured order; then the shared-token nodes the operator configured, for the user who stored a token for them; then the
/// nodes of the organization, oldest first. An id names a configured node first (without regard to
/// letter case); an id the caller cannot use, whether it never existed, was deleted, belongs to another organization or the
/// feature is off, is refused with the one sentence of an unknown node, so no answer tells which. The rules of the URL
/// (https, the host list) are applied at every resolve, before anything is dialed, and nothing is cached: a token is decrypted
/// at most once per resolve.
/// </summary>
public sealed class ProcessingNodeResolver
{
    private readonly NodeOdxNodeRegistry _configured;
    private readonly OrganizationNodeStore _store;
    private readonly UserNodeCredentialStore _credentials;
    private readonly UserNodeAvailability _availability;
    private readonly NodeUrlPolicy _policy;
    private readonly INodeCredentialProtector _protector;

    /// <summary>Initializes the resolver.</summary>
    public ProcessingNodeResolver(NodeOdxNodeRegistry configured, OrganizationNodeStore store,
        UserNodeCredentialStore credentials, UserNodeAvailability availability, NodeUrlPolicy policy,
        INodeCredentialProtector protector)
    {
        _configured = configured;
        _store = store;
        _credentials = credentials;
        _availability = availability;
        _policy = policy;
        _protector = protector;
    }

    // The nodes the operator configured with a token of their own (the first group of the order). A shared-token node, which
    // each user gives a token for, is the second group and is not in here.
    private IReadOnlyList<NodeOdxEndpoint> ServerTokenNodes => _configured.ServerTokenNodes;

    /// <summary>
    /// The node a request that names none runs on: the first server-token node of the configuration, never a node a user
    /// added. This is also what a task queued before nodes were named in the parameters runs on.
    /// </summary>
    /// <exception cref="InvalidOperationException">No node is configured (<see cref="NodeSentences.NoneConfigured"/>).</exception>
    public ResolvedNode ResolveDefault() =>
        ServerTokenNodes.Count > 0 ? ConfiguredNode(ServerTokenNodes[0]) : throw new InvalidOperationException(NodeSentences.NoneConfigured);

    /// <summary>
    /// The node <paramref name="nodeId"/> for a caller in <paramref name="orgSlug"/>; the default node when it names none.
    /// </summary>
    /// <param name="orgSlug">The organization the task or the request is in (the dataset's, or the route's).</param>
    /// <param name="nodeId">The id the request names.</param>
    /// <param name="use">What the node is for (<see cref="NodeUse"/>).</param>
    /// <param name="userNodesAllowed">Whether the roles of the caller allow the nodes users add; false hides them, as the switch does.</param>
    /// <param name="requesterId">The user the task or the request is for: whose token a shared-token node is used with. Null
    /// (a task of the system) has none, so a shared-token node needs a token from it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="NotFoundException">The id names no node the caller can use.</exception>
    /// <exception cref="BadRequestException">The node is refused by the rules of its URL, its token was rejected
    /// (<see cref="NodeUse"/>), or it is a shared-token node and the requester stored no token for it.</exception>
    /// <exception cref="InvalidOperationException">The id is blank and no node is configured.</exception>
    public async Task<ResolvedNode> ResolveAsync(string orgSlug, string? nodeId, NodeUse use, CancellationToken ct,
        bool userNodesAllowed = true, string? requesterId = null)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return ResolveDefault();

        if (_configured.Resolve(nodeId) is { } configured)
            return configured.RequiresUserToken
                ? await ResolveSharedNodeAsync(configured, nodeId, orgSlug, use, userNodesAllowed, requesterId, ct)
                : ConfiguredNode(configured);

        return await ResolveOrgNodeAsync(orgSlug, nodeId, use, ct, userNodesAllowed);
    }

    /// <summary>
    /// The node <paramref name="nodeId"/> of the organization <paramref name="orgSlug"/>, among the nodes the organization added
    /// only: a configured node's id is not found here, which is what a route about the organization's own nodes needs.
    /// </summary>
    /// <exception cref="NotFoundException">The id names no node of the organization, or the feature is off for it.</exception>
    /// <exception cref="BadRequestException">The node is refused by the rules of its URL, or its token was rejected (<see cref="NodeUse"/>).</exception>
    public async Task<ResolvedNode> ResolveOrgNodeAsync(string orgSlug, string? nodeId, NodeUse use, CancellationToken ct,
        bool userNodesAllowed = true)
    {
        if (!userNodesAllowed || !_availability.EnabledFor(orgSlug))
            throw NotFound(nodeId);

        var row = await _store.FindAsync(orgSlug, nodeId?.Trim(), ct) ?? throw NotFound(nodeId);

        // At every resolve, before anything is dialed: a setting turned off after the row was saved stops the row without
        // erasing it, and turning it on brings it back
        var check = _policy.Check(row.Url);
        if (!check.Allowed)
            throw new BadRequestException(check.Sentence!);

        var verified = row.VerifiedAtUtc != null;
        if (use != NodeUse.Request && !verified && row.VerifyError == NodeSentences.TokenRejected)
            throw new BadRequestException(NodeSentences.TokenRejected);

        var token = use != NodeUse.Submit && row.ProtectedToken != null ? _protector.Unprotect(row.ProtectedToken) : null;
        return new ResolvedNode(row.NodeId, NodeSources.Org, row.Title, check.Url.DisplayHost,
            new NodeOdxEndpoint(row.NodeId, check.Url.Canonical, token, row.Title, Guarded: true), row.Version, check.Url);
    }

    /// <summary>
    /// The shared-token node <paramref name="node"/> of the configuration, for the user <paramref name="requesterId"/>: the
    /// token that user stored for it, and the state of that token. The node is as unknown as an organization's node of another
    /// organization while the nodes users add are off for the organization or the roles of the caller. Its address is the
    /// operator's, so the rules of a user-added URL (https, the host list) do not apply to it; what it resolves to is checked
    /// where the connection is made (the guarded client).
    /// </summary>
    /// <exception cref="NotFoundException">The nodes users add are off.</exception>
    /// <exception cref="BadRequestException">The requester stored no token (<see cref="NodeSentences.NeedsToken"/>), or the
    /// last check found it rejected and the use is not a request that looks at the node (<see cref="NodeUse"/>).</exception>
    private async Task<ResolvedNode> ResolveSharedNodeAsync(NodeOdxEndpoint node, string? requestedId, string orgSlug,
        NodeUse use, bool userNodesAllowed, string? requesterId, CancellationToken ct)
    {
        if (!userNodesAllowed || !_availability.EnabledFor(orgSlug))
            throw NotFound(requestedId);

        var title = node.Title ?? node.Id;
        var credential = requesterId == null ? null : await _credentials.FindAsync(requesterId, node.Id, ct);
        if (credential == null)
            throw new BadRequestException(NodeSentences.NeedsToken(title));

        if (use != NodeUse.Request && credential.VerifiedAtUtc == null && credential.VerifyError == NodeSentences.TokenRejected)
            throw new BadRequestException(NodeSentences.TokenRejected);

        var token = use != NodeUse.Submit ? _protector.Unprotect(credential.ProtectedToken) : null;
        return new ResolvedNode(node.Id, NodeSources.Shared, title, null, node with { Token = token }, credential.Version);
    }

    /// <summary>
    /// The nodes a caller in <paramref name="orgSlug"/> may use, in the order of the pickers: the server-token nodes of the
    /// configuration in configured order; then the shared-token nodes the requester stored a token for, in configured order;
    /// then the organization's own, oldest first and by id. The nodes users add and the shared-token nodes are not in the
    /// list while they are off for the organization or the caller's roles. Not the nodes the caller cannot use right now (a
    /// URL the rules refuse is listed: the resolve says why when it is used).
    /// </summary>
    public async Task<IReadOnlyList<UsableNode>> UsableAsync(string orgSlug, CancellationToken ct, bool userNodesAllowed = true,
        string? requesterId = null)
    {
        var usable = ServerTokenNodes
            .Select(n => new UsableNode(n.Id, NodeSources.Config, n.Title ?? n.Id, null))
            .ToList();

        if (!userNodesAllowed || !_availability.EnabledFor(orgSlug))
            return usable;

        if (requesterId != null && _configured.SharedTokenNodes.Count > 0)
        {
            var stored = (await _credentials.ListAsync(requesterId, ct)).Select(c => c.ConfigNodeId).ToHashSet(StringComparer.Ordinal);
            usable.AddRange(_configured.SharedTokenNodes.Where(n => stored.Contains(n.Id))
                .Select(n => new UsableNode(n.Id, NodeSources.Shared, n.Title ?? n.Id, null)));
        }

        foreach (var row in await _store.ListAsync(orgSlug, ct))
            usable.Add(new UsableNode(row.NodeId, NodeSources.Org, row.Title,
                NodeUrl.TryParse(row.Url, out var url) ? url.DisplayHost : null));

        return usable;
    }

    private static ResolvedNode ConfiguredNode(NodeOdxEndpoint node) =>
        new(node.Id, NodeSources.Config, node.Title ?? node.Id, null, node, null);

    private static NotFoundException NotFound(string? nodeId) => new(NodeSentences.NotConfigured(nodeId));
}
