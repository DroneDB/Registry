using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// Resolves configured NodeODX endpoints (config-based registry for the
/// reduced-scope integration - no DB table / admin UI). A configured node is either a server-token node (its token, if any,
/// is the configuration's) or a shared-token node (<see cref="NodeOdxEndpoint.RequiresUserToken"/>: one URL for everybody, a
/// token of their own for each user); <see cref="All"/> has both, and the two views tell them apart.
/// </summary>
public sealed class NodeOdxNodeRegistry
{
    private readonly List<NodeOdxEndpoint> _nodes;
    private readonly Dictionary<string, NodeOdxEndpoint> _byId;

    public NodeOdxNodeRegistry(IOptions<ProcessingPlatformSettings> settings)
    {
        var configured = settings.Value.NodeOdx ?? [];

        _nodes =
        [
            .. configured
                .Where(c => !string.IsNullOrWhiteSpace(c.Url))
                .Select(c => new NodeOdxEndpoint(
                    string.IsNullOrWhiteSpace(c.Id) ? "default" : c.Id.Trim(),
                    c.Url.Trim(),
                    // A shared-token node has no token of its own: each user's is looked up when the node is used
                    c.RequiresUserToken || string.IsNullOrWhiteSpace(c.Token) ? null : c.Token,
                    c.Title,
                    // Its address is the operator's, but every request made with a user's token goes through the guarded client
                    Guarded: c.RequiresUserToken,
                    RequiresUserToken: c.RequiresUserToken,
                    PresetId: string.IsNullOrWhiteSpace(c.PresetId) ? null : c.PresetId.Trim(),
                    MaxImages: c.MaxImages))
        ];
        ServerTokenNodes = [.. _nodes.Where(n => !n.RequiresUserToken)];
        SharedTokenNodes = [.. _nodes.Where(n => n.RequiresUserToken)];

        _byId = new Dictionary<string, NodeOdxEndpoint>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in _nodes)
            _byId.TryAdd(node.Id, node);
    }

    /// <summary>True when at least one NodeODX endpoint is configured.</summary>
    public bool HasNodes => _nodes.Count > 0;

    /// <summary>All configured endpoints, the shared-token ones included.</summary>
    public IReadOnlyList<NodeOdxEndpoint> All => _nodes;

    /// <summary>The configured nodes that carry their own token (<see cref="NodeOdxEndpoint.RequiresUserToken"/> false), in configured order.</summary>
    public IReadOnlyList<NodeOdxEndpoint> ServerTokenNodes { get; }

    /// <summary>The configured nodes each user gives a token for (<see cref="NodeOdxEndpoint.RequiresUserToken"/> true), in configured order.</summary>
    public IReadOnlyList<NodeOdxEndpoint> SharedTokenNodes { get; }

    /// <summary>
    /// The server-token node with this id (without regard to letter case); null when the id names none, a shared-token node
    /// included, and for a blank id.
    /// </summary>
    public NodeOdxEndpoint? ResolveServerToken(string? nodeId) =>
        Resolve(nodeId) is { RequiresUserToken: false } node && !string.IsNullOrWhiteSpace(nodeId) ? node : null;

    /// <summary>The shared-token node with this id (without regard to letter case); null when the id names none, and for a blank id.</summary>
    public NodeOdxEndpoint? ResolveShared(string? nodeId) =>
        Resolve(nodeId) is { RequiresUserToken: true } node && !string.IsNullOrWhiteSpace(nodeId) ? node : null;

    /// <summary>
    /// Resolves an endpoint by id. When <paramref name="nodeId"/> is null/empty the
    /// first configured node is returned. Returns null when no match exists.
    /// </summary>
    public NodeOdxEndpoint? Resolve(string? nodeId = null)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return _nodes.Count > 0 ? _nodes[0] : null;

        return _byId.TryGetValue(nodeId.Trim(), out var node) ? node : null;
    }
}
