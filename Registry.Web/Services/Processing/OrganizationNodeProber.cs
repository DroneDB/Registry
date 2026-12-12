using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The probe of a node on behalf of the current user, an organization's or a shared-token node of the configuration: the permit of the rate limit (one probe of a host per
/// user and interval), taken right before the request is made and never for a call that makes none, then the capability probe
/// (<see cref="NodeCapabilityProbe"/>), and one line in the log with the outcome class, the organization, the node and the
/// host. The line never has the URL or the token.
/// </summary>
public sealed class OrganizationNodeProber
{
    private readonly NodeProbeLimiter _limiter;
    private readonly NodeCapabilityProbe _probe;
    private readonly IAuthManager _auth;
    private readonly ILogger<OrganizationNodeProber> _log;

    /// <summary>Initializes the prober.</summary>
    public OrganizationNodeProber(NodeProbeLimiter limiter, NodeCapabilityProbe probe, IAuthManager auth,
        ILogger<OrganizationNodeProber> log)
    {
        _limiter = limiter;
        _probe = probe;
        _auth = auth;
        _log = log;
    }

    /// <summary>Probes the node at <paramref name="url"/> with <paramref name="token"/> (null: none).</summary>
    /// <param name="orgSlug">The organization the node is, or will be, in (for the log).</param>
    /// <param name="nodeId">The id of the node; null while it is not created (for the log).</param>
    /// <param name="url">The URL, after the rules of the Hub.</param>
    /// <param name="token">The token to probe with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Exceptions.TooManyRequestsException">The user probed this host less than the interval ago.</exception>
    public async Task<NodeProbeResult> ProbeAsync(string orgSlug, string? nodeId, NodeUrl url, string? token,
        CancellationToken ct)
    {
        var result = await RunAsync(url, token, ct);
        _log.LogInformation("Probe of a processing node in organization {OrgSlug}: {Outcome} (node {NodeId} at {DisplayHost})",
            orgSlug, result.Outcome, nodeId ?? "new", url.DisplayHost);
        return result;
    }

    /// <summary>Probes the shared-token node <paramref name="configNodeId"/> of the configuration at <paramref name="url"/> with a token of the user.</summary>
    /// <param name="configNodeId">The id of the node in the configuration (for the log).</param>
    /// <param name="url">The URL of the node.</param>
    /// <param name="token">The token to probe with.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Exceptions.TooManyRequestsException">The user probed this host less than the interval ago.</exception>
    public async Task<NodeProbeResult> ProbeSharedAsync(string configNodeId, NodeUrl url, string token, CancellationToken ct)
    {
        var result = await RunAsync(url, token, ct);
        _log.LogInformation("Probe of shared processing node {ConfigNodeId} with a personal token: {Outcome} (at {DisplayHost})",
            configNodeId, result.Outcome, url.DisplayHost);
        return result;
    }

    // The permit goes first and only right before the request: nothing that makes none (an edit, a refused URL) consumes one
    private async Task<NodeProbeResult> RunAsync(NodeUrl url, string? token, CancellationToken ct)
    {
        _limiter.Acquire(await _auth.GetCurrentUserId() ?? "", url.Host);
        return await _probe.ProbeAsync(url.Canonical, token, ct);
    }
}
