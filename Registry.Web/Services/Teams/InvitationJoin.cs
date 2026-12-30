using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Users;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The step of an acceptance that writes, with the locks of the owners held: the user, the plan information and the
/// memberships as one. When a part fails, no membership stays, the stored plan information is as before and the
/// invitations stay open. A new user can be left without a membership, which opens nothing.
/// </summary>
public sealed class InvitationJoin
{
    private readonly InvitationLookup _invitations;
    private readonly TeamSeats _seats;
    private readonly InvitedUsers _users;
    private readonly InvitationMemberships _memberships;

    public InvitationJoin(InvitationLookup invitations, TeamSeats seats, InvitedUsers users,
        InvitationMemberships memberships)
    {
        _invitations = invitations;
        _seats = seats;
        _users = users;
        _memberships = memberships;
    }

    /// <summary>Joins <paramref name="person"/> to the organizations of the invitations.</summary>
    /// <returns>The user and the slugs of the organizations.</returns>
    public async Task<(User User, IReadOnlyList<string> Organizations)> JoinAsync(PendingInvitations pending,
        InvitedPerson person, InvitationVerdict verdict)
    {
        // One after the other and in one order, so two links of two owners cannot wait on each other
        var locks = new List<IDisposable>();
        try
        {
            foreach (var owner in pending.Owners.Order(StringComparer.Ordinal))
                locks.Add(await _seats.LockAsync(owner));

            // Another request may have used the link, or taken the last place, since the checks
            pending = await _invitations.RequireAgainAsync(pending);
            await pending.EnsureRoomAsync(_seats, person.User?.Id);

            var user = person.User ?? await _users.CreateAsync(pending.Email, person, verdict.Plan);
            await _users.UpdateAsync(user, person, verdict.Deactivated, () => _memberships.AddAsync(pending, user));

            return (user, pending.Invitations.Select(i => i.OrganizationSlug).ToList());
        }
        finally
        {
            foreach (var owned in locks)
                owned.Dispose();
        }
    }
}
