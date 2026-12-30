using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Teams;

/// <summary>A member row of an organization of the owner.</summary>
public sealed record TeamMembership(string OrganizationSlug, string UserId, Common.OrganizationPermissions Permissions);

/// <summary>What is stored about the people of one owner account, read at one moment.</summary>
/// <param name="Seats">The places the people take.</param>
/// <param name="Limits">The places of the plan and how many are taken.</param>
/// <param name="Organizations">Every organization of the owner, by slug.</param>
/// <param name="Members">The member rows of those organizations whose user exists.</param>
/// <param name="Invitations">The invitations to those organizations, open and ended.</param>
/// <param name="Users">User name and address of the owner and of each member, by user id.</param>
/// <param name="ReadAtUtc">The moment it was read for: which invitations are open.</param>
public sealed record TeamRoster(
    SeatMap Seats,
    SeatLimitsDto Limits,
    IReadOnlyList<OrganizationRefDto> Organizations,
    IReadOnlyList<TeamMembership> Members,
    IReadOnlyList<OrganizationInvitation> Invitations,
    IReadOnlyDictionary<string, (string UserName, string? Email)> Users,
    DateTime ReadAtUtc);

/// <summary>
/// The people of an owner account and the limits of its plan. Who writes a member or an invitation holds the lock of the
/// owner around the check and the write (<see cref="LockAsync"/>), so requests that arrive together cannot both take the
/// last place. An organization without an owner has no limit.
/// </summary>
public sealed class TeamSeats
{
    // One per process, by owner id
    private static readonly KeyedAsyncLock Owners = new();

    private readonly RegistryContext _context;
    private readonly ApplicationDbContext _identity;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly TimeProvider _time;

    public TeamSeats(RegistryContext context, ApplicationDbContext identity, IUserAuthSnapshotProvider accounts,
        TimeProvider time)
    {
        _context = context;
        _identity = identity;
        _accounts = accounts;
        _time = time;
    }

    /// <summary>
    /// Holds the people of <paramref name="ownerId"/> for a check and the write that follows it. Not reentrant.
    /// </summary>
    /// <returns>The lease; disposing it releases the lock. With no owner there is nothing to hold.</returns>
    public Task<IDisposable> LockAsync(string? ownerId, CancellationToken ct = default) =>
        Owners.AcquireAsync(ownerId == null ? [] : [ownerId], ct);

    /// <summary>
    /// The people of <paramref name="ownerId"/> as stored now, in a number of queries that does not depend on how many
    /// organizations or people there are.
    /// </summary>
    public async Task<TeamRoster> ReadAsync(string ownerId, CancellationToken ct = default)
    {
        var organizations = await _context.Organizations.AsNoTracking()
            .Where(o => o.OwnerId == ownerId)
            .OrderBy(o => o.Slug)
            .Select(o => new OrganizationRefDto(o.Slug, o.Name))
            .ToListAsync(ct);
        var members = await _context.OrganizationsUsers.AsNoTracking()
            .Where(u => u.Organization.OwnerId == ownerId)
            .Select(u => new TeamMembership(u.OrganizationSlug, u.UserId, u.Permissions))
            .ToListAsync(ct);
        var invitations = await _context.OrganizationInvitations.AsNoTracking()
            .Where(i => i.Organization.OwnerId == ownerId)
            .ToListAsync(ct);

        var ids = members.Select(m => m.UserId).Append(ownerId).Distinct().ToList();
        var users = await _identity.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName, u.Email })
            .ToDictionaryAsync(u => u.Id, u => (UserName: u.UserName!, u.Email), ct);

        // A row of a user who is gone takes no place and is shown to nobody
        members = members.Where(m => users.ContainsKey(m.UserId)).ToList();

        var now = _time.GetUtcNow().UtcDateTime;
        var seats = members
            .Select(m => new Seat(m.UserId, users[m.UserId].Email, m.OrganizationSlug, m.Permissions))
            .Concat(invitations.Where(i => InvitationRules.IsOpen(i, now)).Select(InvitationRules.SeatOf))
            .ToList();

        var map = new SeatMap(ownerId, users.GetValueOrDefault(ownerId).Email, seats);
        var count = map.Count();
        var plan = (await _accounts.GetAsync(ownerId)).Plan;

        return new TeamRoster(map,
            new SeatLimitsDto(plan.MaxEditors, plan.MaxViewers, count.Editors, count.Viewers),
            organizations, members, invitations, users, now);
    }

    /// <summary>
    /// Refuses <paramref name="changes"/> that the plan of <paramref name="ownerId"/> has no place for
    /// (<see cref="SeatMap.Missing"/>). Hold <see cref="LockAsync"/> until the changes are written.
    /// </summary>
    /// <exception cref="SeatLimitException">A count would go above its maximum.</exception>
    public Task EnsureRoomAsync(string? ownerId, IReadOnlyCollection<Seat> changes, CancellationToken ct = default) =>
        EnsureAsync(ownerId, (seats, limits) => seats.Missing(changes, limits.MaxEditors, limits.MaxViewers), ct);

    /// <summary>
    /// Refuses the acceptance of <paramref name="accepted"/>, invitations of one link, when the plan has become too
    /// small for who accepts (<see cref="SeatMap.MissingToAccept"/>).
    /// </summary>
    /// <param name="ownerId">The owner of the organizations of the invitations.</param>
    /// <param name="accepted">The open invitations.</param>
    /// <param name="userId">Id of who accepts, or null when the account does not exist yet.</param>
    /// <param name="ct">Ends the reads.</param>
    /// <exception cref="SeatLimitException">The count of the class of the person is above its maximum.</exception>
    public Task EnsureMayAcceptAsync(string? ownerId, IEnumerable<OrganizationInvitation> accepted, string? userId,
        CancellationToken ct = default)
    {
        var invited = accepted.Select(InvitationRules.SeatOf).ToList();
        return EnsureAsync(ownerId,
            (seats, limits) => seats.MissingToAccept(invited, userId, limits.MaxEditors, limits.MaxViewers), ct);
    }

    private async Task EnsureAsync(string? ownerId, Func<SeatMap, SeatLimitsDto, bool?> missing, CancellationToken ct)
    {
        if (ownerId == null)
            return;

        // Without a limit nothing is read
        var plan = (await _accounts.GetAsync(ownerId)).Plan;
        if (plan.MaxEditors == null && plan.MaxViewers == null)
            return;

        var roster = await ReadAsync(ownerId, ct);
        if (missing(roster.Seats, roster.Limits) is { } editor)
            throw new SeatLimitException(editor, roster.Limits);
    }
}
