using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// Records on the row that holds the token a task ran with that the node answered to it: a task that completed on an
/// organization's node verifies the node, one that completed on a shared-token node verifies the credential of the user it
/// ran for. The write is made only while the row is as the run read it (<see cref="ResolvedNode.Version"/>): a token or an
/// address changed during the run is not vouched for by a run that used the old one. It runs where a task runs, so it needs
/// the two stores and nothing else.
/// </summary>
public sealed class NodeVerificationWriter
{
    private readonly OrganizationNodeStore _nodes;
    private readonly UserNodeCredentialStore _credentials;

    /// <summary>Initializes the writer.</summary>
    public NodeVerificationWriter(OrganizationNodeStore nodes, UserNodeCredentialStore credentials)
    {
        _nodes = nodes;
        _credentials = credentials;
    }

    /// <summary>The run on <paramref name="node"/> completed: the row of its token is verified, unless it changed since it was read.</summary>
    /// <param name="orgSlug">The organization of the task.</param>
    /// <param name="requesterId">The user the task ran for (whose credential a shared-token node used).</param>
    /// <param name="node">The node the run resolved.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when the row was written; false when it changed, is gone, or the node has no row to write (a configured server-token node).</returns>
    public Task<bool> CompletedAsync(string orgSlug, string? requesterId, ResolvedNode node, CancellationToken ct)
    {
        if (node.Version is not { } readVersion)
            return Task.FromResult(false);

        return node.Source switch
        {
            NodeSources.Org => _nodes.WriteVerificationAsync(orgSlug, node.Id, readVersion, verified: true, error: null, ct),
            NodeSources.Shared when requesterId != null =>
                _credentials.WriteVerificationAsync(requesterId, node.Id, readVersion, verified: true, error: null, ct),
            _ => Task.FromResult(false)
        };
    }
}
