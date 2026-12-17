using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.NodeOdx;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The tokens a user stores for the shared-token nodes of the configuration (one URL for everybody, a token of each user's
/// own): list them, save, test and remove one. The routes act on the signed-in user alone and take no user id, so no one,
/// an administrator of the instance included, reaches another user's token; a token is stored encrypted and never returned,
/// only whether there is one and what the node last said to it. Saving probes the node with the token first: a URL that does
/// not answer as a node, or that redirects away, stores nothing, while a rejected token or an unreachable node is stored
/// as the state of the token. All of it is refused while the nodes users add are off for the user.
/// </summary>
public sealed class UserNodeCredentialManager
{
    private readonly UserNodeAccess _access;
    private readonly NodeOdxNodeRegistry _configured;
    private readonly UserNodeCredentialStore _store;
    private readonly INodeCredentialProtector _protector;
    private readonly OrganizationNodeProber _prober;
    private readonly ILogger<UserNodeCredentialManager> _log;

    /// <summary>Initializes the manager.</summary>
    public UserNodeCredentialManager(UserNodeAccess access, NodeOdxNodeRegistry configured, UserNodeCredentialStore store,
        INodeCredentialProtector protector, OrganizationNodeProber prober,
        ILogger<UserNodeCredentialManager> log)
    {
        _access = access;
        _configured = configured;
        _store = store;
        _protector = protector;
        _prober = prober;
        _log = log;
    }

    /// <summary>One row for each shared-token node of the configuration, in configured order, with the state of the user's token for it.</summary>
    /// <exception cref="ForbiddenException">The nodes users add are off for the user.</exception>
    public async Task<IReadOnlyList<NodeCredentialDto>> ListAsync(CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(null);
        var stored = (await _store.ListAsync(await UserIdAsync(), ct)).ToDictionary(c => c.ConfigNodeId, StringComparer.Ordinal);
        return [.. _configured.SharedTokenNodes.Select(n => Describe(n, stored.GetValueOrDefault(n.Id)))];
    }

    /// <summary>
    /// Stores the token of the user for a shared-token node, after the node answered to it. A token already stored is
    /// replaced (its version goes up, so a check of the old token never marks the new one).
    /// </summary>
    /// <exception cref="NotFoundException">The id names no configured node.</exception>
    /// <exception cref="BadRequestException">The node is a server-token node, or the token is missing or too long.</exception>
    /// <exception cref="InvalidFieldException">The URL of the node does not answer as a node, or redirects away (nothing is stored).</exception>
    /// <exception cref="ConflictException">The token was saved by another request of the user at the same time.</exception>
    /// <exception cref="TooManyRequestsException">The user probed this host less than the interval ago (429).</exception>
    public async Task<NodeCredentialDto> SaveAsync(string nodeId, NodeCredentialSaveDto? request, CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(null);
        var userId = await UserIdAsync();
        var node = KnownNode(nodeId);
        if (!node.RequiresUserToken)
            throw new BadRequestException(NodeSentences.NoPersonalToken);

        var token = OrganizationNodeRules.Token(request?.Token)
                    ?? throw new InvalidFieldException("token", "Enter your token.");
        var url = UrlOf(node);

        var probe = await _prober.ProbeSharedAsync(node.Id, url, token, ct);
        if (!probe.IsNodeState)
            throw new InvalidFieldException("token", probe.Sentence!);

        var now = DateTime.UtcNow;
        var row = await _store.FindAsync(userId, node.Id, ct, tracking: true);
        if (row == null)
        {
            row = new UserNodeCredential { UserId = userId, ConfigNodeId = node.Id, CreatedAtUtc = now, Version = 1 };
            _store.Add(row);
        }
        else
        {
            row.Version++;
        }

        row.ProtectedToken = _protector.Protect(token);
        row.UpdatedAtUtc = now;
        row.VerifiedAtUtc = probe.IsVerified ? now : null;
        row.VerifyError = probe.IsVerified ? null : probe.Sentence;

        if (!await _store.SaveAsync(row))
            throw new ConflictException("The token was changed meanwhile; load it again and repeat the change");

        _log.LogInformation("Personal token stored for shared processing node {ConfigNodeId} at {DisplayHost} ({Outcome})",
            node.Id, url.DisplayHost, probe.Outcome);
        return Describe(node, row);
    }

    /// <summary>Tests the stored token: one probe with it, and the answer is written to it when the node answered as a node and the token is still the one that was probed.</summary>
    /// <exception cref="NotFoundException">The id names no configured node, or the user stored no token for it.</exception>
    /// <exception cref="TooManyRequestsException">The user probed this host less than the interval ago (429).</exception>
    public async Task<NodeTestResultDto> TestAsync(string nodeId, CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(null);
        var userId = await UserIdAsync();
        var node = KnownNode(nodeId);
        var row = node.RequiresUserToken ? await _store.FindAsync(userId, node.Id, ct) : null;
        if (row == null)
            throw new NotFoundException(NodeSentences.NotConfigured(nodeId));

        var url = UrlOf(node);
        var probe = await _prober.ProbeSharedAsync(node.Id, url, _protector.Unprotect(row.ProtectedToken), ct);

        // Only what is a state of the token is kept, and only while the token is the one that was probed
        if (probe.IsNodeState)
            await _store.WriteVerificationAsync(userId, node.Id, row.Version, probe.IsVerified, probe.Sentence, ct);

        _log.LogInformation("Personal token for shared processing node {ConfigNodeId} at {DisplayHost} tested ({Outcome})",
            node.Id, url.DisplayHost, probe.Outcome);
        return new NodeTestResultDto(probe.IsVerified, probe.Sentence);
    }

    /// <summary>Removes the stored token of the user for the node; there being none is no error, nor is a node that takes no personal token.</summary>
    /// <exception cref="NotFoundException">The id names no configured node.</exception>
    public async Task DeleteAsync(string nodeId, CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(null);
        var userId = await UserIdAsync();
        var node = KnownNode(nodeId);

        if (node.RequiresUserToken && await _store.DeleteAsync(userId, node.Id, ct))
            _log.LogInformation("Personal token removed for shared processing node {ConfigNodeId}", node.Id);
    }

    // The configured node an id names, in its own spelling; a blank id names none (it would be the first node)
    private NodeOdxEndpoint KnownNode(string? nodeId) =>
        (string.IsNullOrWhiteSpace(nodeId) ? null : _configured.Resolve(nodeId))
        ?? throw new NotFoundException(NodeSentences.NotConfigured(nodeId));

    // The address is the operator's, so the rules of a user-added URL do not apply; it must still be a URL a node can have
    private static NodeUrl UrlOf(NodeOdxEndpoint node) =>
        NodeUrl.TryParse(node.Url, out var url) ? url : throw new BadRequestException(NodeSentences.BadUrl);

    private async Task<string> UserIdAsync() => await _access.CurrentUserIdAsync() ?? throw new NotSignedInException();

    private static NodeCredentialDto Describe(NodeOdxEndpoint node, UserNodeCredential? row) =>
        new(node.Id, node.Title ?? node.Id, row != null, row?.VerifiedAtUtc != null, row?.VerifyError,
            node.PresetId == null ? null : NodePresetCatalog.Find(node.PresetId)?.TokenHelpUrl);
}
