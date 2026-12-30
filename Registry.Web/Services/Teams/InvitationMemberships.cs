using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The registry part of an acceptance: the member rows, the deletion of the invitations and the records of the log,
/// written in one save.
/// </summary>
public sealed class InvitationMemberships
{
    private readonly RegistryContext _context;
    private readonly OrganizationMembershipService _memberships;
    private readonly AccountActivityLog _activity;
    private readonly UserManager<User> _userManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly ILogger<InvitationMemberships> _logger;

    public InvitationMemberships(RegistryContext context, OrganizationMembershipService memberships,
        AccountActivityLog activity, UserManager<User> userManager, IUserAuthSnapshotProvider accounts,
        ILogger<InvitationMemberships> logger)
    {
        _context = context;
        _memberships = memberships;
        _activity = activity;
        _userManager = userManager;
        _accounts = accounts;
        _logger = logger;
    }

    /// <summary>Makes <paramref name="user"/> a member of what the invitations say; the caller holds the locks.</summary>
    public async Task AddAsync(PendingInvitations pending, User user)
    {
        try
        {
            var tracked = await _context.OrganizationInvitations
                .Include(i => i.Organization)
                .Where(i => i.TokenHash == pending.TokenHash)
                .ToListAsync();
            var accepted = tracked.Where(i => pending.Invitations.Any(p => p.Id == i.Id)).ToList();

            var senderIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in accepted.Select(i => i.InvitedBy).Distinct())
                if (await _userManager.FindByNameAsync(name) is { } sender)
                    senderIds[name] = sender.Id;

            foreach (var invitation in accepted)
            {
                var level = await _memberships.JoinAsync(invitation.OrganizationSlug, user.Id, invitation.Permissions,
                    senderIds.GetValueOrDefault(invitation.InvitedBy));
                _activity.Add(invitation.Organization, user.RequiredUserName(), ActivityActions.InvitationAccepted,
                    invitation.Email, newValue: AccountActivityLog.Level(level));
            }

            _context.OrganizationInvitations.RemoveRange(accepted);
            await _context.SaveChangesAsync();

            var guest = (await _accounts.GetAsync(user.Id)).IsGuest;
            foreach (var invitation in accepted)
                _logger.LogInformation("Invitation {InvitationId} accepted by user {UserName}{Guest}", invitation.Id,
                    user.UserName, guest ? " as a guest" : "");
        }
        catch
        {
            // Nothing of a failed save may go out with a later one of the request
            _context.ChangeTracker.Clear();
            throw;
        }
    }
}
