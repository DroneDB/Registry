using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The copy of a node from one organization to another, for the user who administers both. The administrator of the target
/// organization may copy the nodes of the organizations they administer by membership: owning one or holding the Admin
/// permission in it. The rights an administrator of the instance has over every organization do not count for the source, so
/// nobody lists every organization's nodes this way; a node of an organization the user does not administer that way is
/// as unknown as one that never existed. The copy is a new node (<see cref="OrganizationNodeManager.AddAsync"/>: the same
/// rules of the URL, the same probe, with the source's token, the same limit and title rule), independent of its source from
/// then on. The token is copied on the server: it is read, decrypted, probed and encrypted again, and no response has it.
/// </summary>
public sealed class OrganizationNodeImporter
{
    private readonly UserNodeRouteGate _access;
    private readonly OrganizationRights _rights;
    private readonly OrganizationNodeStore _store;
    private readonly OrganizationNodeRules _rules;
    private readonly OrganizationNodeManager _manager;
    private readonly INodeCredentialProtector _protector;
    private readonly IAuthManager _auth;

    /// <summary>Initializes the importer.</summary>
    public OrganizationNodeImporter(UserNodeRouteGate access, OrganizationRights rights, OrganizationNodeStore store,
        OrganizationNodeRules rules, OrganizationNodeManager manager, INodeCredentialProtector protector, IAuthManager auth)
    {
        _access = access;
        _rights = rights;
        _store = store;
        _rules = rules;
        _manager = manager;
        _protector = protector;
        _auth = auth;
    }

    /// <summary>
    /// The nodes the user may copy into <paramref name="orgSlug"/> (an administrator of it): those of every other organization
    /// the user administers by membership that holds any, by organization slug, each organization's nodes oldest first.
    /// </summary>
    /// <exception cref="ForbiddenException">The nodes users add are off, or the user does not administer the organization.</exception>
    /// <exception cref="NotFoundException">There is no such organization.</exception>
    public async Task<IReadOnlyList<ImportableOrganizationDto>> ListAsync(string orgSlug, CancellationToken ct)
    {
        await _access.EnsureOrganizationAdminAsync(orgSlug, ct);
        var sources = (await _rights.AdministeredByMembershipAsync(await CurrentUserIdAsync(), ct))
            .Where(o => !string.Equals(o.Slug, orgSlug, StringComparison.Ordinal)).ToList();

        var nodes = (await _store.ListOfAsync([.. sources.Select(o => o.Slug)], ct)).ToLookup(n => n.OrgSlug);
        return
        [
            .. sources.Where(o => nodes[o.Slug].Any())
                .Select(o => new ImportableOrganizationDto(o.Slug, o.Name, [.. nodes[o.Slug].Select(Describe)]))
        ];
    }

    /// <summary>
    /// Copies the node of another organization into <paramref name="orgSlug"/> (an administrator of it): a new node with the
    /// URL, the token and the provider of the source and the title the request gives.
    /// </summary>
    /// <exception cref="NotFoundException">The node is unknown, deleted, or in an organization the user does not administer by membership (one answer for all).</exception>
    /// <exception cref="InvalidFieldException">A field is refused (the title, the preset, the URL), or the URL does not answer as a node (400).</exception>
    /// <exception cref="ConflictException">The organization has reached its limit, or has a node with this title (409).</exception>
    /// <exception cref="TooManyRequestsException">The host was probed less than the interval ago (429).</exception>
    public async Task<OrganizationNodeDto> ImportAsync(string orgSlug, OrganizationNodeImportDto? request, CancellationToken ct)
    {
        // The organization's own slug, which the add counts the limit by
        orgSlug = await _access.EnsureOrganizationAdminAsync(orgSlug, ct);
        if (request == null)
            throw new BadRequestException("The import is missing.");

        var source = await FindSourceAsync(orgSlug, request.SourceOrgSlug, request.SourceNodeId, ct)
                     ?? throw new NotFoundException(NodeSentences.NotConfigured(request.SourceNodeId));

        var title = OrganizationNodeRules.Title(request.Title);
        var preset = _rules.Preset(source.Provider);
        var url = _rules.Url(OrganizationNodeRules.UrlSent(preset, source.Url));
        var token = source.ProtectedToken == null ? null : _protector.Unprotect(source.ProtectedToken);

        return await _manager.AddAsync(orgSlug, new OrganizationNodeManager.NewNode(title, url, token, preset?.Id),
            new OrganizationNodeManager.ImportedFrom(source.OrgSlug, source.NodeId), ct);
    }

    // The node to copy, when it is one the user may copy: in another organization that the user administers by membership
    private async Task<OrganizationProcessingNode?> FindSourceAsync(string targetSlug, string? sourceSlug, string? nodeId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceSlug) || string.Equals(sourceSlug, targetSlug, StringComparison.Ordinal))
            return null;

        var administered = await _rights.AdministeredByMembershipAsync(await CurrentUserIdAsync(), ct);
        return administered.Any(o => string.Equals(o.Slug, sourceSlug, StringComparison.Ordinal))
            ? await _store.FindAsync(sourceSlug, nodeId?.Trim(), ct)
            : null;
    }

    private async Task<string> CurrentUserIdAsync() => await _auth.GetCurrentUserId() ?? throw new NotSignedInException();

    private static ImportableNodeDto Describe(OrganizationProcessingNode row)
    {
        var url = NodeUrl.TryParse(row.Url, out var parsed) ? parsed : null;
        return new ImportableNodeDto(row.NodeId, row.Title, row.Provider, url?.DisplayHost, row.VerifiedAtUtc != null,
            row.VerifyError, url is { IsHttps: false });
    }
}
