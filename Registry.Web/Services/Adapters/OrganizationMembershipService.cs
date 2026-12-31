using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Teams;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// The one implementation of organization membership rows, used by the organization member
/// routes (<c>/orgs/{orgSlug}/members</c>) and the administrator routes (<c>/users/{userName}/orgs</c>).
/// It does not authorize: each caller checks who may change the members first. Every grant records
/// <see cref="OrganizationUser.GrantedAt"/> and <see cref="OrganizationUser.GrantedBy"/>.
/// A new member and a higher level need a free place in the plan of the owner (<see cref="TeamSeats"/>), and every
/// change is written with its record in the log of the account.
/// <para>Codes: an unknown organization or user 404, already a member 409, the organization's owner as
/// the target 400, not a member 404.</para>
/// </summary>
public sealed class OrganizationMembershipService
{
    private readonly RegistryContext _context;
    private readonly ApplicationDbContext _identity;
    private readonly ILookupNormalizer _normalizer;
    private readonly TeamSeats _seats;
    private readonly AccountActivityLog _activity;
    private readonly ILogger<OrganizationMembershipService> _logger;

    public OrganizationMembershipService(RegistryContext context, ApplicationDbContext identity,
        ILookupNormalizer normalizer, TeamSeats seats, AccountActivityLog activity,
        ILogger<OrganizationMembershipService> logger)
    {
        _context = context;
        _identity = identity;
        _normalizer = normalizer;
        _seats = seats;
        _activity = activity;
        _logger = logger;
    }

    /// <summary>The organization <paramref name="orgSlug"/> with its members, tracked.</summary>
    /// <exception cref="Exceptions.NotFoundException">There is no such organization.</exception>
    public async Task<Organization> GetWithMembersAsync(string orgSlug, CancellationToken ct = default) =>
        await _context.Organizations
            .Include(o => o.Users)
            .FirstOrDefaultAsync(o => o.Slug == orgSlug, ct)
        ?? throw new NotFoundException($"Organization '{orgSlug}' not found");

    /// <summary>Makes <paramref name="userName"/> a member of <paramref name="organization"/> (loaded by
    /// <see cref="GetWithMembersAsync"/>) with <paramref name="permissions"/>, granted by <paramref name="grantedBy"/>.</summary>
    /// <exception cref="SeatLimitException">The plan of the owner has no free place.</exception>
    public async Task AddAsync(Organization organization, string userName, OrganizationPermissions permissions,
        User grantedBy, CancellationToken ct = default)
    {
        var user = await FindUserAsync(userName, ct);
        using var seats = await _seats.LockAsync(organization.OwnerId, ct);

        if (await CurrentMembershipAsync(organization.Slug, user.Id, ct) != null)
            throw new ConflictException("User is already a member of this organization");

        if (organization.OwnerId == user.Id)
            throw new BadRequestException("Cannot add the owner of the organization as a member");

        await EnsureRoomAsync(organization, user, permissions, ct);

        _context.OrganizationsUsers.Add(NewRow(organization.Slug, user.Id, permissions, grantedBy.Id));
        await RemoveInvitationsAsync(organization.Slug, user.Email, ct);
        _activity.Add(organization, grantedBy.RequiredUserName(), ActivityActions.MemberAdded, user.RequiredUserName(),
            newValue: AccountActivityLog.Level(permissions));
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "User {UserName} added to organization {OrgSlug} with permission {Permission} by {GrantedBy}",
            userName, organization.Slug, permissions, grantedBy.UserName);
    }

    /// <summary>
    /// Makes <paramref name="userId"/> a member with <paramref name="permissions"/> at least: a member keeps a higher
    /// level. For an accepted invitation, whose places are checked by the caller, who holds the lock of the owner; the
    /// row is written by the caller's next save.
    /// </summary>
    /// <returns>The level of the member.</returns>
    public async Task<OrganizationPermissions> JoinAsync(string orgSlug, string userId,
        OrganizationPermissions permissions, string? grantedBy, CancellationToken ct = default)
    {
        var row = await CurrentMembershipAsync(orgSlug, userId, ct);
        if (row == null)
        {
            _context.OrganizationsUsers.Add(NewRow(orgSlug, userId, permissions, grantedBy));
            return permissions;
        }

        if (row.Permissions < permissions)
        {
            row.Permissions = permissions;
            row.GrantedAt = DateTime.UtcNow;
            row.GrantedBy = grantedBy;
        }

        return row.Permissions;
    }

    /// <summary>
    /// The user names that are a member of an organization, whoever owns it and whatever the plan of the owner, and
    /// the addresses that are invited to one.
    /// </summary>
    /// <param name="nowUtc">The moment an invitation must be open at.</param>
    /// <param name="ct">Ends the reads.</param>
    public async Task<MembershipsDto> ListMembershipsAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        // The invitations first: who accepts one between the two reads is then in both lists. The other way round the
        // person would be in neither, and the website would take the account for one that nobody needs
        var invited = await _context.OrganizationInvitations.AsNoTracking()
            .Where(i => i.ExpiresAtUtc > nowUtc)
            .Select(i => i.Email)
            .Distinct()
            .OrderBy(email => email)
            .ToListAsync(ct);
        var ids = await _context.OrganizationsUsers.AsNoTracking().Select(u => u.UserId).Distinct().ToListAsync(ct);
        var names = await _identity.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => u.UserName!)
            .OrderBy(name => name)
            .ToListAsync(ct);

        return new MembershipsDto(names, invited);
    }

    /// <summary>Changes the permissions of the member <paramref name="userName"/>; the change is a new grant
    /// by <paramref name="grantedBy"/>.</summary>
    /// <exception cref="SeatLimitException">The plan of the owner has no free place for the higher level.</exception>
    public async Task UpdateAsync(Organization organization, string userName, OrganizationPermissions permissions,
        User grantedBy, CancellationToken ct = default)
    {
        var user = await FindUserAsync(userName, ct);
        using var seats = await _seats.LockAsync(organization.OwnerId, ct);
        var membership = await RequireMembershipAsync(organization, user,
            "Cannot change the permissions of the owner of the organization", ct);

        await EnsureRoomAsync(organization, user, permissions, ct);

        var oldPermission = membership.Permissions;
        membership.Permissions = permissions;
        membership.GrantedAt = DateTime.UtcNow;
        membership.GrantedBy = grantedBy.Id;
        if (oldPermission != permissions)
            _activity.Add(organization, grantedBy.RequiredUserName(), ActivityActions.MemberChanged,
                user.RequiredUserName(), AccountActivityLog.Level(oldPermission), AccountActivityLog.Level(permissions));
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation(
            "User {UserName} permission in organization {OrgSlug} changed from {OldPermission} to {NewPermission} by {ChangedBy}",
            userName, organization.Slug, oldPermission, permissions, grantedBy.UserName);
    }

    /// <summary>Removes the member <paramref name="userName"/>.</summary>
    public async Task RemoveAsync(Organization organization, string userName, User removedBy,
        CancellationToken ct = default)
    {
        var user = await FindUserAsync(userName, ct);
        var membership = await RequireMembershipAsync(organization, user,
            "Cannot remove the owner from the organization", ct);

        Remove(membership, organization, user, removedBy.RequiredUserName());
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation("User {UserName} removed from organization {OrgSlug} by {RemovedBy}",
            userName, organization.Slug, removedBy.UserName);
    }

    /// <summary>
    /// Removes every membership of <paramref name="user"/> in the organizations of <paramref name="ownerId"/>, or in
    /// every organization without one.
    /// </summary>
    /// <param name="user">The member.</param>
    /// <param name="ownerId">The owner whose organizations the user leaves, or null for every organization.</param>
    /// <param name="removedBy">User name of who removes them.</param>
    /// <param name="ct">Ends the read and the write.</param>
    /// <returns>The number of memberships removed.</returns>
    public async Task<int> RemoveFromAllAsync(User user, string? ownerId, string removedBy,
        CancellationToken ct = default)
    {
        var memberships = await _context.OrganizationsUsers
            .Include(u => u.Organization)
            .Where(u => u.UserId == user.Id && (ownerId == null || u.Organization.OwnerId == ownerId))
            .ToListAsync(ct);

        foreach (var membership in memberships)
            Remove(membership, membership.Organization, user, removedBy);
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation("Removed {Count} organization memberships of user {UserName} by {RemovedBy}",
            memberships.Count, user.UserName, removedBy);
        return memberships.Count;
    }

    /// <summary>
    /// Adds the members and the invitations of <paramref name="sourceSlug"/> to <paramref name="targetSlug"/> (an
    /// organization merge): each member keeps its permissions and its recorded grant (the merge, by
    /// <paramref name="grantedBy"/>, is the grant when none was recorded). A user who is already a member of the target,
    /// or its owner, is skipped, as an address the target already invites. No limit applies, as for a transfer.
    /// Returns the number of members added.
    /// </summary>
    public async Task<int> CopyPeopleAsync(string sourceSlug, string targetSlug, User grantedBy,
        CancellationToken ct = default)
    {
        var source = await GetWithMembersAsync(sourceSlug, ct);
        var target = await GetWithMembersAsync(targetSlug, ct);
        var now = DateTime.UtcNow;

        var joining = (source.Users ?? [])
            .Where(member => member.UserId != target.OwnerId &&
                             target.Users?.Any(u => u.UserId == member.UserId) != true)
            .ToList();
        var ids = joining.Select(member => member.UserId).ToList();
        var names = await _identity.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.UserName!, ct);

        foreach (var member in joining)
        {
            _context.OrganizationsUsers.Add(new OrganizationUser
            {
                OrganizationSlug = target.Slug,
                UserId = member.UserId,
                Permissions = member.Permissions,
                GrantedAt = member.GrantedAt ?? now,
                GrantedBy = member.GrantedAt == null ? grantedBy.Id : member.GrantedBy
            });
            // A row of a user who is gone has nobody to name
            if (names.TryGetValue(member.UserId, out var name))
                _activity.Add(target, grantedBy.RequiredUserName(), ActivityActions.MemberAdded, name,
                    newValue: AccountActivityLog.Level(member.Permissions));
            _logger.LogInformation("Member {UserId} of {SourceOrgSlug} joins {TargetOrgSlug} as {Permission}",
                member.UserId, sourceSlug, targetSlug, member.Permissions);
        }

        await CopyInvitationsAsync(source, target, ct);
        await _context.SaveChangesAsync(ct);
        return joining.Count;
    }

    /// <summary>The user called <paramref name="userName"/>.</summary>
    /// <exception cref="NotFoundException">No user has this name.</exception>
    public async Task<User> FindUserAsync(string userName, CancellationToken ct = default)
    {
        var normalized = _normalizer.NormalizeName(userName);
        return await _identity.Users.FirstOrDefaultAsync(u => u.NormalizedUserName == normalized, ct)
               ?? throw UnknownUser(userName);
    }

    private static OrganizationUser NewRow(string orgSlug, string userId, OrganizationPermissions permissions,
        string? grantedBy) => new()
    {
        OrganizationSlug = orgSlug,
        UserId = userId,
        Permissions = permissions,
        GrantedAt = DateTime.UtcNow,
        GrantedBy = grantedBy
    };

    // Who is a member has nothing to accept: the invitation to the address goes with the same save
    private async Task RemoveInvitationsAsync(string orgSlug, string? email, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(email))
            return;

        var address = InvitationRules.NormalizeEmail(email);
        _context.OrganizationInvitations.RemoveRange(await _context.OrganizationInvitations
            .Where(i => i.OrganizationSlug == orgSlug && i.Email == address)
            .ToListAsync(ct));
    }

    // The links keep working: the copies have the same token. An organization without owner has no invitations
    private async Task CopyInvitationsAsync(Organization source, Organization target, CancellationToken ct)
    {
        if (target.OwnerId == null)
            return;

        var invited = await _context.OrganizationInvitations.AsNoTracking()
            .Where(i => i.OrganizationSlug == target.Slug)
            .Select(i => i.Email)
            .ToListAsync(ct);
        var coming = await _context.OrganizationInvitations.AsNoTracking()
            .Where(i => i.OrganizationSlug == source.Slug)
            .ToListAsync(ct);

        foreach (var invitation in coming.Where(i => !invited.Contains(i.Email, StringComparer.OrdinalIgnoreCase)))
        {
            invitation.Id = Guid.NewGuid();
            invitation.OrganizationSlug = target.Slug;
            _context.OrganizationInvitations.Add(invitation);
        }
    }

    /// <summary>The 404 of a user name that no user has: the message names it, at the <c>userName</c> member of the request (D-047, FR-ORG-23).</summary>
    internal static NotFoundException UnknownUser(string userName)
    {
        var message = $"No user named {userName}";
        return new NotFoundException(message)
        {
            FieldErrors = new Dictionary<string, string[]> { ["userName"] = [message] }
        };
    }

    private Task EnsureRoomAsync(Organization organization, User user, OrganizationPermissions permissions,
        CancellationToken ct) =>
        _seats.EnsureRoomAsync(organization.OwnerId,
            [new Seat(user.Id, user.Email, organization.Slug, permissions)], ct);

    private void Remove(OrganizationUser membership, Organization organization, User user, string removedBy)
    {
        _context.OrganizationsUsers.Remove(membership);
        _activity.Add(organization, removedBy, ActivityActions.MemberRemoved, user.RequiredUserName(),
            AccountActivityLog.Level(membership.Permissions));
    }

    private async Task<OrganizationUser> RequireMembershipAsync(Organization organization, User user,
        string ownerMessage, CancellationToken ct)
    {
        if (organization.OwnerId == user.Id)
            throw new BadRequestException(ownerMessage);

        return await CurrentMembershipAsync(organization.Slug, user.Id, ct)
               ?? throw new NotFoundException("User is not a member of this organization");
    }

    // The row as stored now: the organization was loaded before the lock was taken, and another request may have
    // written the row since
    private async Task<OrganizationUser?> CurrentMembershipAsync(string orgSlug, string userId, CancellationToken ct)
    {
        var row = await _context.OrganizationsUsers
            .FirstOrDefaultAsync(u => u.OrganizationSlug == orgSlug && u.UserId == userId, ct);
        if (row == null)
        {
            foreach (var gone in _context.OrganizationsUsers.Local
                         .Where(u => u.OrganizationSlug == orgSlug && u.UserId == userId).ToList())
                _context.Entry(gone).State = EntityState.Detached;
            return null;
        }

        await _context.Entry(row).ReloadAsync(ct);
        return row;
    }
}
