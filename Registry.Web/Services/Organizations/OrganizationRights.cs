using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Organizations;

/// <summary>
/// What a user is in an organization, by its members and not by the datasets: the one definition of a member of an
/// organization, used wherever a feature is for "the members" (the member list), and the check of "the administrators"
/// (the management of the members, the logos, the report settings), which is the row
/// <see cref="PermissionMatrix.OrganizationManageMembers"/> of the permission matrix asked of the access resolver: its
/// rules (a deactivated account, a server administrator, the owner, the level of a member) live there only, and a
/// refusal is logged as the refusal of any guarded action is.
/// </summary>
public sealed class OrganizationRights
{
    private readonly IAuthManager _authManager;
    private readonly RegistryContext _context;
    private readonly IDatasetResolver _datasets;
    private readonly IDatasetAccessResolver _access;
    private readonly IUserAuthSnapshotProvider _accounts;

    public OrganizationRights(IAuthManager authManager, RegistryContext context, IDatasetResolver datasets,
        IDatasetAccessResolver access, IUserAuthSnapshotProvider accounts)
    {
        _accounts = accounts;
        _authManager = authManager;
        _context = context;
        _datasets = datasets;
        _access = access;
    }

    /// <summary>
    /// Throws unless the current user is a member of the organization <paramref name="orgSlug"/>
    /// (<see cref="IsMemberAsync"/>): <c>NotFoundException</c> for an unknown organization, <c>ForbiddenException</c>
    /// for a user who is not a member.
    /// </summary>
    public async Task RequireMemberAsync(string orgSlug, CancellationToken ct = default)
    {
        var org = await _datasets.GetRequiredOrganizationAsync(orgSlug, ct: ct);
        if (!await IsMemberAsync(org, await _authManager.GetCurrentUserId(), ct))
            throw await _authManager.RefusalAsync(AccessDeniedMessages.OrganizationMemberRequired);
    }

    /// <summary>
    /// Throws unless the current user is an administrator of the organization <paramref name="orgSlug"/>: the row
    /// <see cref="PermissionMatrix.OrganizationManageMembers"/>, asked of the access resolver. <c>NotFoundException</c>
    /// for an unknown organization, <c>ForbiddenException</c> for a user who may not manage it (the end of the session
    /// for a deactivated account).
    /// </summary>
    /// <returns>The organization, as it is stored (its own slug, whatever spelling of it the caller had).</returns>
    public Task<Organization> RequireAdministratorAsync(string orgSlug, CancellationToken ct = default) =>
        _access.ResolveOrganizationAsync(orgSlug, PermissionMatrix.OrganizationManageMembers, ct: ct);

    /// <summary>
    /// Throws unless the current user is an administrator of <paramref name="org"/>, which the caller already holds (with
    /// its members): the check of <see cref="RequireAdministratorAsync(string, CancellationToken)"/>.
    /// </summary>
    public Task RequireAdministratorAsync(Organization org) =>
        _access.EnsureAccessAsync(org, PermissionMatrix.OrganizationManageMembers);

    /// <summary>
    /// Whether the user <paramref name="userId"/> (null: anonymous) is a member of <paramref name="org"/>, whatever the
    /// permission: an administrator of the instance, its owner, or one of its members, while the plan lets the ownership
    /// or the membership count (<see cref="AccountRules.PermissionsAsync"/>). A deactivated account is none of them.
    /// </summary>
    public async Task<bool> IsMemberAsync(Organization org, string? userId, CancellationToken ct = default)
    {
        if (userId == null || await _authManager.IsCurrentUserDeactivated())
            return false;

        if (await _authManager.IsUserAdmin())
            return true;

        var membership = org.OwnerId == userId ? null : await MembershipAsync(org, userId, ct);
        return await _accounts.PermissionsAsync(org.OwnerId, userId, membership?.Permissions) != null;
    }

    /// <summary>
    /// The organizations <paramref name="userId"/> administers by membership alone: the ones they own and the ones where a
    /// member row gives them the <see cref="OrganizationPermissions.Admin"/> permission, oldest slug first. The rights an
    /// administrator of the instance has over every organization do not count here: this is who a user IS in an
    /// organization, for what must not be offered to a person only because they can administer everything. The plan
    /// rule applies (<see cref="AccountRules.PermissionsAsync"/>).
    /// </summary>
    public async Task<List<Organization>> AdministeredByMembershipAsync(string userId, CancellationToken ct = default)
    {
        var candidates = await _context.Organizations.AsNoTracking()
            .Where(o => o.OwnerId == userId ||
                        o.Users.Any(u => u.UserId == userId && u.Permissions == OrganizationPermissions.Admin))
            .OrderBy(o => o.Slug)
            .ToListAsync(ct);

        var administered = new List<Organization>(candidates.Count);
        foreach (var org in candidates)
        {
            // A candidate the user does not own has an Admin row
            if (await _accounts.PermissionsAsync(org.OwnerId, userId, OrganizationPermissions.Admin) != null)
                administered.Add(org);
        }

        return administered;
    }

    // From the members the organization was loaded with, else from the table
    private async Task<OrganizationUser?> MembershipAsync(Organization org, string userId, CancellationToken ct) =>
        org.Users != null
            ? org.Users.FirstOrDefault(u => u.UserId == userId)
            : await _context.OrganizationsUsers.AsNoTracking()
                .FirstOrDefaultAsync(u => u.OrganizationSlug == org.Slug && u.UserId == userId, ct);
}
