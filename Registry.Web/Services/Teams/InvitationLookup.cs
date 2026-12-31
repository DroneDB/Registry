using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;

namespace Registry.Web.Services.Teams;

/// <summary>The open invitations of one link.</summary>
/// <param name="TokenHash">The hash of its token.</param>
/// <param name="Invitations">The invitations, each with its organization, by the name of it.</param>
public sealed record PendingInvitations(string TokenHash, IReadOnlyList<OrganizationInvitation> Invitations)
{
    /// <summary>The invited address.</summary>
    public string Email => Invitations[0].Email;

    /// <summary>The owners of the organizations: one, unless an organization was transferred since.</summary>
    public IReadOnlyList<string> Owners => Invitations.Select(i => i.Organization.OwnerId!).Distinct().ToList();

    /// <summary>Refuses the acceptance when the plan of an owner has become too small for who accepts.</summary>
    /// <param name="seats">The places of the owners.</param>
    /// <param name="userId">Id of who accepts, or null when it is not known.</param>
    /// <exception cref="SeatLimitException">A plan has no place.</exception>
    public async Task EnsureRoomAsync(TeamSeats seats, string? userId)
    {
        foreach (var owner in Owners)
            await seats.EnsureMayAcceptAsync(owner, Invitations.Where(i => i.Organization.OwnerId == owner), userId);
    }
}

/// <summary>
/// What a link gives to whoever holds its token: its own invitations and nothing else. An invitation counts only while
/// the owner of its organization has a team.
/// </summary>
public sealed class InvitationLookup
{
    private readonly RegistryContext _context;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly SignInThrottle _throttle;
    private readonly IdentityProviderOptions _identity;
    private readonly TimeProvider _time;
    private readonly BrandReader _brands;

    public InvitationLookup(RegistryContext context, IUserAuthSnapshotProvider accounts, SignInThrottle throttle,
        IOptions<IdentityProviderOptions> identity, TimeProvider time, BrandReader brands)
    {
        _brands = brands;
        _context = context;
        _accounts = accounts;
        _throttle = throttle;
        _identity = identity.Value;
        _time = time;
    }

    /// <summary>Where the accounts of this server come from: <c>directory</c>, <c>website</c> or <c>local</c>.</summary>
    public string SignIn => _identity.LdapEnabled ? "directory" : _identity.ExternalAuthEnabled ? "website" : "local";

    /// <summary>The open invitations of <paramref name="token"/>.</summary>
    /// <exception cref="NotFoundException">
    /// No invitation has the token, or no owner of them has a team. It counts as a sign-in attempt of the address of the
    /// request.
    /// </exception>
    /// <exception cref="GoneException">The invitations have ended.</exception>
    /// <exception cref="TooManyRequestsException">The attempts of the address are spent.</exception>
    public async Task<PendingInvitations> RequireAsync(string token, HttpContext http, CancellationToken ct = default)
    {
        var hash = InvitationRules.TokenHash(token);
        var usable = await ReadAsync(hash, ct);
        if (usable.Count == 0)
        {
            _throttle.CountAttempt(http);
            throw InvitationRefusals.Gone();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var open = usable.Where(i => InvitationRules.IsOpen(i, now)).ToList();
        return open.Count > 0
            ? new PendingInvitations(hash, open)
            : throw new GoneException("This invitation has ended");
    }

    /// <summary>
    /// The open invitations of the link as stored now: for who holds the locks of the owners and is about to use them.
    /// </summary>
    /// <exception cref="NotFoundException">They are gone meanwhile: used or cancelled.</exception>
    public async Task<PendingInvitations> RequireAgainAsync(PendingInvitations pending, CancellationToken ct = default)
    {
        var owners = pending.Owners;
        var now = _time.GetUtcNow().UtcDateTime;
        var still = (await ReadAsync(pending.TokenHash, ct))
            .Where(i => InvitationRules.IsOpen(i, now) && owners.Contains(i.Organization.OwnerId!))
            .ToList();
        return still.Count > 0 ? pending with { Invitations = still } : throw InvitationRefusals.Gone();
    }

    /// <summary>What the page of the link shows.</summary>
    public async Task<InvitationOpeningDto> OpenAsync(string token, HttpContext http, CancellationToken ct = default)
    {
        _throttle.EnsureAllowed(http);
        var pending = await RequireAsync(token, http, ct);
        var organizations = pending.Invitations
            .Select(i => new InvitedOrganizationDto(i.Organization.Name, i.Permissions))
            .ToList();

        // A link whose organizations got two owners since is nobody's brand
        var brand = pending.Owners.Count == 1 ? await _brands.OfAsync(pending.Owners[0], ct) : null;

        return new InvitationOpeningDto(pending.Email,
            brand?.Name ?? InvitationRules.CustomerName(organizations.Select(o => o.Name).ToList()),
            pending.Invitations.MaxBy(i => i.CreatedAtUtc)!.InvitedBy, organizations, brand, SignIn);
    }

    private async Task<List<OrganizationInvitation>> ReadAsync(string tokenHash, CancellationToken ct)
    {
        var invitations = await _context.OrganizationInvitations.AsNoTracking()
            .Include(i => i.Organization)
            .Where(i => i.TokenHash == tokenHash)
            .ToListAsync(ct);

        var usable = new List<OrganizationInvitation>();
        foreach (var invitation in invitations.OrderBy(i => i.Organization.Name, StringComparer.OrdinalIgnoreCase))
            if (invitation.Organization.OwnerId is { } owner && (await _accounts.GetAsync(owner)).HasTeam)
                usable.Add(invitation);

        return usable;
    }
}
