using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The gate of the routes of an organization's nodes: the nodes users add are on for the user in the organization
/// (<see cref="UserNodeAccess"/>; 403 when they are not, before anything else is looked at), then the right the route
/// needs in the organization, by the rules of the organization routes everywhere else.
/// </summary>
public sealed class UserNodeRouteGate
{
    private readonly UserNodeAccess _access;
    private readonly IDatasetAccessResolver _datasets;
    private readonly OrganizationRights _rights;

    /// <summary>Initializes the gate.</summary>
    public UserNodeRouteGate(UserNodeAccess access, IDatasetAccessResolver datasets, OrganizationRights rights)
    {
        _access = access;
        _datasets = datasets;
        _rights = rights;
    }

    /// <summary>
    /// The gate of a route that members use (the list, a test, the options and the status of a node): the feature is on for the
    /// user in the organization (403 when it is not), and the user writes to the organization (a write member, the owner or an
    /// administrator of the instance; 404 for an unknown organization, 403 for a reader).
    /// </summary>
    /// <returns>The id of the user, which the routes that use a token of the user's own look it up by.</returns>
    /// <exception cref="ForbiddenException">The feature is off, or the user may not write to the organization.</exception>
    /// <exception cref="NotFoundException">There is no such organization.</exception>
    public async Task<string?> EnsureWriteMemberAsync(string orgSlug, CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(orgSlug);
        await _datasets.ResolveOrganizationAsync(orgSlug, AccessType.Write, ct: ct);
        return await _access.CurrentUserIdAsync();
    }

    /// <summary>
    /// The gate of a route that manages the nodes (add, change, remove): the feature is on for the user in the organization
    /// (403 when it is not), and the user administers the organization.
    /// </summary>
    /// <returns>
    /// The slug of the organization as it is stored, which is the one to key on: the database finds an organization by
    /// a slug in any letter case where its collation ignores case, and two spellings of one organization must not count as two.
    /// </returns>
    /// <exception cref="ForbiddenException">The feature is off, or the user does not administer the organization.</exception>
    /// <exception cref="NotFoundException">There is no such organization.</exception>
    public async Task<string> EnsureOrganizationAdminAsync(string orgSlug, CancellationToken ct)
    {
        await _access.EnsureEnabledAsync(orgSlug);
        return (await _rights.RequireAdministratorAsync(orgSlug, ct)).Slug;
    }
}
