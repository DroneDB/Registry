using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The people of the account of the signed-in owner (<c>/team</c>), and the log of the account and of one of its
/// organizations.
/// </summary>
public sealed class TeamPeople
{
    private const string OwnersOnly = "Only the owner of organizations whose plan has a team can manage its people";

    private readonly IAuthManager _authManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly RegistryContext _context;
    private readonly TeamSeats _seats;
    private readonly AccountActivityLog _activity;
    private readonly OrganizationMembers _members;
    private readonly OrganizationRights _rights;

    public TeamPeople(IAuthManager authManager, IUserAuthSnapshotProvider accounts, RegistryContext context,
        TeamSeats seats, AccountActivityLog activity, OrganizationMembers members, OrganizationRights rights)
    {
        _authManager = authManager;
        _accounts = accounts;
        _context = context;
        _seats = seats;
        _activity = activity;
        _members = members;
        _rights = rights;
    }

    /// <summary>The people of the owner: the owner and each member once, the invitations and the places of the plan.</summary>
    public async Task<TeamDto> GetAsync(CancellationToken ct = default)
    {
        var owner = await RequireOwnerAsync(ct);
        var roster = await _seats.ReadAsync(owner.Id, ct);
        var names = roster.Organizations.ToDictionary(o => o.Slug, o => o.Name);
        var memberships = roster.Members.Where(m => m.UserId != owner.Id).ToLookup(m => m.UserId);

        var people = memberships
            .Select(member => new TeamPersonDto(roster.Users[member.Key].UserName, roster.Users[member.Key].Email,
                false, roster.Seats.IsEditor(member.Key),
                member.OrderBy(m => m.OrganizationSlug, StringComparer.Ordinal)
                    .Select(m => new PersonOrganizationDto(m.OrganizationSlug, names[m.OrganizationSlug], m.Permissions))
                    .ToList()))
            .OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase)
            .Prepend(new TeamPersonDto(owner.RequiredUserName(), owner.Email, true, true, []))
            .ToList();

        var invitations = roster.Invitations
            .OrderBy(i => i.Email, StringComparer.Ordinal)
            .ThenBy(i => i.OrganizationSlug, StringComparer.Ordinal)
            .Select(i => InvitationRules.ToDto(i, names[i.OrganizationSlug], roster.ReadAtUtc))
            .ToList();

        return new TeamDto(roster.Limits, people, invitations, roster.Organizations);
    }

    /// <summary>
    /// Removes <paramref name="userName"/> from every organization of the owner; nothing when the user is in none. What
    /// the user made there stays.
    /// </summary>
    public async Task RemoveAsync(string userName, CancellationToken ct = default) =>
        await _members.RemoveFromOwnerAsync(await RequireOwnerAsync(ct), userName, ct);

    /// <summary>The log of the account of the owner, newest first.</summary>
    public async Task<List<ActivityDto>> ActivityAsync(long? before, int limit, CancellationToken ct = default) =>
        await _activity.ListAsync((await RequireOwnerAsync(ct)).Id, before, limit, ct);

    /// <summary>The log of one organization, for who may manage its members.</summary>
    public async Task<List<ActivityDto>> ActivityAsync(string orgSlug, long? before, int limit,
        CancellationToken ct = default) =>
        await _activity.ListAsync(await _rights.RequireAdministratorAsync(orgSlug, ct), before, limit, ct);

    // The signed-in user, who must own organizations and have a team
    private async Task<User> RequireOwnerAsync(CancellationToken ct)
    {
        var user = await _authManager.GetRequiredCurrentUser();

        if (!(await _accounts.GetAsync(user.Id)).HasTeam ||
            !await _context.Organizations.AnyAsync(o => o.OwnerId == user.Id, ct))
            throw await _authManager.RefusalAsync(OwnersOnly);

        return user;
    }
}
