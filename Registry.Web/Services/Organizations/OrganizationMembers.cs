using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Organizations;

/// <summary>The members of an organization (out of <c>OrganizationsManager</c>).</summary>
public sealed class OrganizationMembers
{
    private readonly IAuthManager _authManager;
    private readonly OrganizationMembershipService _memberships;
    private readonly ApplicationDbContext _appContext;
    private readonly IOptions<AccountOptions> _accounts;
    private readonly OrganizationRights _rights;
    private readonly TeamSeats _seats;
    private readonly IOptions<IdentityProviderOptions> _identity;

    public OrganizationMembers(IAuthManager authManager, OrganizationMembershipService memberships,
        ApplicationDbContext appContext, IOptions<AccountOptions> accounts,
        OrganizationRights rights, TeamSeats seats, IOptions<IdentityProviderOptions> identity)
    {
        _seats = seats;
        _identity = identity;
        _authManager = authManager;
        _memberships = memberships;
        _appContext = appContext;
        _accounts = accounts;
        _rights = rights;
    }

    public bool IsMemberManagementEnabled => _accounts.Value.EnableOrganizationMemberManagement;

    /// <summary>
    /// The members of an organization (their user names, e-mails and levels), for those who may see and manage them:
    /// the row <see cref="PermissionMatrix.OrganizationManageMembers"/> (a server administrator, the owner, a member
    /// with the Admin level). Another member is refused as for any action of that row.
    /// </summary>
    public async Task<IEnumerable<OrganizationMemberDto>> GetMembers(string orgSlug, CancellationToken ct = default)
    {
        var org = await _memberships.GetWithMembersAsync(orgSlug, ct);

        await _rights.RequireAdministratorAsync(org);

        var members = new List<OrganizationMemberDto>();

        // A person is an editor over all the organizations of the owner, not in this one only
        var seats = org.OwnerId == null ? null : (await _seats.ReadAsync(org.OwnerId, ct)).Seats;

        foreach (var orgUser in org.Users ?? Enumerable.Empty<OrganizationUser>())
        {
            var user = await _appContext.Users.FindAsync([orgUser.UserId], ct);
            if (user == null) continue;

            var grantedByUser = !string.IsNullOrEmpty(orgUser.GrantedBy)
                ? await _appContext.Users.FindAsync([orgUser.GrantedBy], ct)
                : null;

            members.Add(new OrganizationMemberDto
            {
                UserName = user.UserName,
                Email = user.Email,
                Permissions = orgUser.Permissions,
                IsEditor = seats?.IsEditor(orgUser.UserId) ?? orgUser.Permissions > OrganizationPermissions.ReadOnly,
                GrantedAt = orgUser.GrantedAt,
                GrantedBy = grantedByUser?.UserName
            });
        }

        // By user name, as the Hub shows them: the table has no order of its own, so without this a page
        // of members changes order between two calls (FR-ORG-26)
        return members.OrderBy(m => m.UserName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<bool> MayAddByNameAsync() =>
        !_accounts.Value.OnlyAdministratorsAddByName(_identity.Value) || await _authManager.IsUserAdmin();

    // The organization (with its members) whose members the current user is about to change: it must
    // exist, the user must be allowed to manage its members, and the feature must be on. The access
    // check comes before the feature check, so an anonymous caller gets 401 and a stranger 403
    private async Task<(Organization Org, User CurrentUser)> GetOrganizationToManageMembers(string orgSlug,
        CancellationToken ct)
    {
        var org = await _memberships.GetWithMembersAsync(orgSlug, ct);

        await _rights.RequireAdministratorAsync(org);
        var currentUser = await _authManager.GetRequiredCurrentUser();

        EnsureMemberManagement();

        return (org, currentUser);
    }

    private void EnsureMemberManagement()
    {
        if (!IsMemberManagementEnabled)
            throw new ForbiddenException("Organization member management is disabled");
    }

    /// <summary>
    /// Adds a member (whoever may manage the members, while the feature is on). Where people are invited by address
    /// (<see cref="AccountOptions.OnlyAdministratorsAddByName"/>), only an administrator of the server adds by name:
    /// a name tells who has an account, and a member must agree to join.
    /// </summary>
    public async Task AddMember(string orgSlug, string userName, OrganizationPermissions permissions = OrganizationPermissions.ReadWrite,
        CancellationToken ct = default)
    {
        var (org, currentUser) = await GetOrganizationToManageMembers(orgSlug, ct);
        if (!await MayAddByNameAsync())
            throw new ForbiddenException("Only an administrator can add a member by user name: invite the person by e-mail");

        await _memberships.AddAsync(org, userName, permissions, currentUser, CancellationToken.None);
    }

    /// <summary>Changes the permissions of a member.</summary>
    public async Task UpdateMemberPermission(string orgSlug, string userName, OrganizationPermissions permission,
        CancellationToken ct = default)
    {
        var (org, currentUser) = await GetOrganizationToManageMembers(orgSlug, ct);
        await _memberships.UpdateAsync(org, userName, permission, currentUser, CancellationToken.None);
    }

    /// <summary>Removes a member.</summary>
    public async Task RemoveMember(string orgSlug, string userName, CancellationToken ct = default)
    {
        var (org, currentUser) = await GetOrganizationToManageMembers(orgSlug, ct);
        await _memberships.RemoveAsync(org, userName, currentUser, CancellationToken.None);
    }

    /// <summary>
    /// Removes <paramref name="userName"/> from every organization of <paramref name="owner"/>, who is the current user
    /// (while the feature is on); nothing when the user is in none.
    /// </summary>
    /// <exception cref="NotFoundException">There is no such user.</exception>
    public async Task RemoveFromOwnerAsync(User owner, string userName, CancellationToken ct = default)
    {
        EnsureMemberManagement();

        var user = await _memberships.FindUserAsync(userName, ct);
        if (user.Id == owner.Id)
            throw new BadRequestException("Cannot remove the owner from the organization");

        await _memberships.RemoveFromAllAsync(user, owner.Id, owner.RequiredUserName(), CancellationToken.None);
    }

    /// <summary>Removes <paramref name="user"/> from every organization: the deletion of the user.</summary>
    public async Task RemoveFromAllAsync(User user) =>
        await _memberships.RemoveFromAllAsync(user, ownerId: null, await _authManager.SafeGetCurrentUserName());
}
