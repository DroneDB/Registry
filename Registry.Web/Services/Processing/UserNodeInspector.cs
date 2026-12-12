using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.NodeOdx;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The options and the status of a processing node a member may use in an organization: a node the operator configured, a
/// shared-token node (read with the token the caller stored for it), or one the organization added. What the node says is read live, as for the configured nodes (<see cref="ProcessingNodeCatalog"/>),
/// and what goes wrong is told by the sentences of the nodes: never the URL, the token or the text of an exception.
/// </summary>
public sealed class UserNodeInspector
{
    private readonly UserNodeRouteGate _access;
    private readonly ProcessingNodeResolver _resolver;
    private readonly INodeOdxClient _client;
    private readonly NodeCapabilityProbe _probe;
    private readonly OrganizationNodeProber _prober;
    private readonly OrganizationNodeStore _store;
    private readonly ILogger<UserNodeInspector> _log;

    /// <summary>Initializes the inspector.</summary>
    public UserNodeInspector(UserNodeRouteGate access, ProcessingNodeResolver resolver, INodeOdxClient client,
        NodeCapabilityProbe probe, OrganizationNodeProber prober, OrganizationNodeStore store,
        ILogger<UserNodeInspector> log)
    {
        _access = access;
        _resolver = resolver;
        _client = client;
        _probe = probe;
        _prober = prober;
        _store = store;
        _log = log;
    }

    /// <summary>
    /// The processing options of the node, read live, with the help of each written out as the configured nodes' are.
    /// </summary>
    /// <exception cref="NotFoundException">The id names no node the caller can use in the organization.</exception>
    /// <exception cref="BadRequestException">The rules of the Hub refuse the node's URL, or the node refused or failed the request (a node sentence).</exception>
    public async Task<IReadOnlyList<NodeOdxOptionDto>> GetOptionsAsync(string orgSlug, string nodeId, CancellationToken ct)
    {
        var node = await ResolveForCallerAsync(orgSlug, nodeId, ct);

        // The node's own words may carry what was sent to it: the caller is told the sentence of the failure
        return await BestEffort.GetAsync<IReadOnlyList<NodeOdxOptionDto>>(
            async () => [.. (await _client.GetOptionsAsync(node.Endpoint, ct))
                .Select(o => new NodeOdxOptionDto(o.Name, o.Type, o.Domain, ProcessingNodeCatalog.FillHelp(o), o.Value))],
            ex => throw new BadRequestException(Explain(ex, "Options", node, orgSlug)), ct);
    }

    /// <summary>
    /// Whether the node is reachable, and its queue capacity. A node that cannot be reached, rejects the token or is no node is
    /// reported (<c>Reachable</c> false with the sentence that says why), not thrown.
    /// </summary>
    /// <exception cref="NotFoundException">The id names no node the caller can use in the organization.</exception>
    /// <exception cref="BadRequestException">The rules of the Hub refuse the node's URL.</exception>
    public async Task<ProcessingNodeStatusDto> GetStatusAsync(string orgSlug, string nodeId, CancellationToken ct)
    {
        var node = await ResolveForCallerAsync(orgSlug, nodeId, ct);

        return await BestEffort.GetAsync(
            async () =>
            {
                var info = await _client.GetInfoAsync(node.Endpoint, ct);
                return new ProcessingNodeStatusDto(node.Id, Reachable: true, info.Version, info.Engine, info.EngineVersion,
                    info.TaskQueueCount, info.MaxParallelTasks, ErrorMessage: null);
            },
            ex => new ProcessingNodeStatusDto(node.Id, Reachable: false, null, null, null, 0, 0,
                ErrorMessage: Explain(ex, "Status", node, orgSlug)), ct);
    }

    /// <summary>
    /// Tests a node the organization added (members who write to it): one probe with its stored token, and the answer is
    /// written to the node when it answered as a node and the node is still as it was read. A URL that does not answer as a
    /// node, or that redirects away, is told to the caller and changes nothing.
    /// </summary>
    /// <exception cref="NotFoundException">The id names no node of the organization (a configured node's id is none).</exception>
    /// <exception cref="BadRequestException">The rules of the Hub refuse the URL the node has now.</exception>
    /// <exception cref="TooManyRequestsException">The host was probed less than the interval ago (429).</exception>
    public async Task<NodeTestResultDto> TestAsync(string orgSlug, string nodeId, CancellationToken ct)
    {
        await _access.EnsureWriteMemberAsync(orgSlug, ct);
        var node = await _resolver.ResolveOrgNodeAsync(orgSlug, nodeId, NodeUse.Request, ct);
        var url = node.Url!;

        var probe = await _prober.ProbeAsync(orgSlug, node.Id, url, node.Endpoint.Token, ct);

        // Only what is a state of a node is kept, and only while the node is the one that was probed
        if (probe.IsNodeState)
            await _store.WriteVerificationAsync(orgSlug, node.Id, node.Version!.Value, probe.IsVerified, probe.Sentence, ct);

        _log.LogInformation("Processing node of organization {OrgSlug} tested: node {NodeId} at {DisplayHost} ({Outcome})",
            orgSlug, node.Id, url.DisplayHost, probe.Outcome);
        return new NodeTestResultDto(probe.IsVerified, probe.Sentence);
    }

    // The node a member looks at: the gate of the route, then the node as the caller may use it (a shared-token node with the
    // caller's own token, which the caller must have stored)
    private async Task<ResolvedNode> ResolveForCallerAsync(string orgSlug, string nodeId, CancellationToken ct)
    {
        var userId = await _access.EnsureWriteMemberAsync(orgSlug, ct);
        return await _resolver.ResolveAsync(orgSlug, nodeId, NodeUse.Request, ct, requesterId: userId);
    }

    // The sentence of a failed request to a node, and one line in the log with it
    private string Explain(Exception failure, string request, ResolvedNode node, string orgSlug)
    {
        var sentence = _probe.Explain(failure).Sentence!;
        _log.LogInformation("{Request} of processing node {NodeId} in organization {OrgSlug} not read: {Reason}",
            request, node.Id, orgSlug, sentence);
        return sentence;
    }
}
