using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Common;

namespace Registry.Web.Services.Teams;

/// <summary>
/// One level of one person in one organization of an owner: a member, or an open invitation (no user). The same shape
/// says what a request is about to write.
/// </summary>
/// <param name="UserId">Id of the user, or null for an invitation.</param>
/// <param name="Email">The address of the person, or null when the user has none.</param>
/// <param name="OrganizationSlug">The organization.</param>
/// <param name="Permissions">The level.</param>
public sealed record Seat(string? UserId, string? Email, string OrganizationSlug, OrganizationPermissions Permissions);

/// <summary>The places of a plan that are taken.</summary>
/// <param name="Editors">Persons with a level above <see cref="OrganizationPermissions.ReadOnly"/> somewhere.</param>
/// <param name="Viewers">Persons who only read.</param>
public sealed record SeatCount(int Editors, int Viewers);

/// <summary>
/// The persons of an owner account and the places they take, counted over all the organizations of the owner: each person
/// once, with the highest level. An invitation to the address of a user who is in the map is that user. The owner is
/// always one editor.
/// </summary>
public sealed class SeatMap
{
    private readonly string _ownerId;
    private readonly string? _ownerEmail;
    private readonly IReadOnlyList<Seat> _seats;

    /// <param name="ownerId">Id of the owner of the account.</param>
    /// <param name="ownerEmail">Address of the owner, or null.</param>
    /// <param name="seats">The members and the open invitations of the organizations of the owner.</param>
    public SeatMap(string ownerId, string? ownerEmail, IReadOnlyList<Seat> seats)
    {
        _ownerId = ownerId;
        _ownerEmail = ownerEmail;
        _seats = seats;
    }

    /// <summary>The places taken now.</summary>
    public SeatCount Count() => Count(Levels(_seats, AddressOwners(_seats)));

    /// <summary>Whether the user takes the place of an editor.</summary>
    public bool IsEditor(string userId) =>
        Levels(_seats, AddressOwners(_seats)).GetValueOrDefault(userId) > OrganizationPermissions.ReadOnly;

    /// <summary>
    /// Which places are missing for <paramref name="changes"/>: true for those of the editors, false for those of the
    /// viewers, null when the changes fit. Only a change that gives a person more than they have in that organization
    /// is judged, and it is refused only when it raises a count above its maximum: an account that is over its limit
    /// after a smaller plan keeps its people, and a removal or a lower level always works.
    /// </summary>
    /// <param name="changes">The members or invitations about to be written.</param>
    /// <param name="maxEditors">Editors the plan has, or null for no limit.</param>
    /// <param name="maxViewers">Viewers the plan has, or null for no limit.</param>
    public bool? Missing(IReadOnlyCollection<Seat> changes, int? maxEditors, int? maxViewers)
    {
        var owners = AddressOwners(_seats.Concat(changes));
        var held = _seats.ToLookup(s => (Person(s, owners), s.OrganizationSlug));
        if (!changes.Any(c => held[(Person(c, owners), c.OrganizationSlug)].All(s => s.Permissions < c.Permissions)))
            return null;

        var before = Count(Levels(_seats, owners));
        var after = Count(Levels(_seats.Where(s => !changes.Any(c => Replaces(c, s))).Concat(changes), owners));

        if (after.Editors > maxEditors && after.Editors > before.Editors)
            return true;
        if (after.Viewers > maxViewers && after.Viewers > before.Viewers)
            return false;
        return null;
    }

    /// <summary>
    /// <see cref="Missing"/> for the acceptance of invitations that take their places already: refused only when the count
    /// of the class of the person who accepts is above its maximum once the invitations are that person's memberships.
    /// </summary>
    /// <param name="accepted">The invitations of one link, as seats.</param>
    /// <param name="userId">Id of who accepts, or null when the account does not exist yet.</param>
    /// <param name="maxEditors">Editors the plan has, or null for no limit.</param>
    /// <param name="maxViewers">Viewers the plan has, or null for no limit.</param>
    public bool? MissingToAccept(IReadOnlyCollection<Seat> accepted, string? userId, int? maxEditors, int? maxViewers)
    {
        if (accepted.Count == 0)
            return null;

        var seats = userId == null
            ? _seats
            : _seats.Select(s => accepted.Any(a => Replaces(a, s)) ? s with { UserId = userId } : s).ToList();
        var owners = AddressOwners(seats);
        var levels = Levels(seats, owners);
        var count = Count(levels);
        var person = userId ?? Person(accepted.First(), owners);

        if (levels.GetValueOrDefault(person) > OrganizationPermissions.ReadOnly)
            return count.Editors > maxEditors ? true : null;
        return count.Viewers > maxViewers ? false : null;
    }

    private static bool Replaces(Seat change, Seat seat) =>
        seat.OrganizationSlug == change.OrganizationSlug && (change.UserId != null
            ? seat.UserId == change.UserId
            : seat.UserId == null && string.Equals(seat.Email, change.Email, StringComparison.OrdinalIgnoreCase));

    // Which user each address belongs to: the owner first
    private Dictionary<string, string> AddressOwners(IEnumerable<Seat> seats)
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(_ownerEmail))
            owners[_ownerEmail] = _ownerId;

        foreach (var seat in seats)
            if (seat.UserId != null && !string.IsNullOrEmpty(seat.Email))
                owners.TryAdd(seat.Email, seat.UserId);

        return owners;
    }

    // A user id, or "@" and the address of somebody who is only invited
    private static string Person(Seat seat, Dictionary<string, string> owners) =>
        seat.UserId ?? (owners.TryGetValue(seat.Email!, out var userId) ? userId : "@" + seat.Email!.ToLowerInvariant());

    private Dictionary<string, OrganizationPermissions> Levels(IEnumerable<Seat> seats,
        Dictionary<string, string> owners)
    {
        var levels = new Dictionary<string, OrganizationPermissions> { [_ownerId] = OrganizationPermissions.Admin };
        foreach (var seat in seats)
        {
            var person = Person(seat, owners);
            if (!levels.TryGetValue(person, out var level) || seat.Permissions > level)
                levels[person] = seat.Permissions;
        }

        return levels;
    }

    private static SeatCount Count(Dictionary<string, OrganizationPermissions> levels)
    {
        var editors = levels.Values.Count(level => level > OrganizationPermissions.ReadOnly);
        return new SeatCount(editors, levels.Count - editors);
    }
}
