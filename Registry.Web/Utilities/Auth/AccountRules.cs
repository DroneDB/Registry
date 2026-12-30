using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// The one rule of what the plan of an account is worth, to itself and to others. Every check of an owner or of a member
/// asks here. The answers come from <see cref="UserAuthSnapshot"/>s, so they cost no query once those are cached.
/// </summary>
public static class AccountRules
{
    /// <summary>
    /// Whether the account <paramref name="userId"/> has service (<see cref="UserAuthSnapshot.HasService"/>): what opens
    /// the public data and the share links of an owner. False for null.
    /// </summary>
    public static async Task<bool> HasServiceAsync(this IUserAuthSnapshotProvider accounts, string? userId) =>
        userId != null && (await accounts.GetAsync(userId)).HasService;

    /// <summary>
    /// What <paramref name="userId"/> is in an organization of <paramref name="ownerId"/> in which their member row
    /// gives <paramref name="membership"/> (null: no row): Admin for the owner while the account has service, the level
    /// of the row while the owner has a team (or the organization has no owner). Null when neither counts: the user then
    /// has only the access of somebody who is not a member. A deactivated account is nothing anywhere. Administrators of
    /// the server are not judged here.
    /// </summary>
    public static async Task<OrganizationPermissions?> PermissionsAsync(this IUserAuthSnapshotProvider accounts,
        string? ownerId, string userId, OrganizationPermissions? membership)
    {
        var account = await accounts.GetAsync(userId);
        if (account.IsDeactivated)
            return null;

        if (ownerId == userId)
            return account.HasService ? OrganizationPermissions.Admin : null;

        if (membership == null || ownerId != null && !(await accounts.GetAsync(ownerId)).HasTeam)
            return null;

        return membership;
    }

    /// <summary>
    /// Whether <paramref name="userId"/> is a member of an organization whose owner has a team: what lets an account
    /// without a plan sign in and stay signed in.
    /// </summary>
    public static async Task<bool> IsTeamMemberAsync(this IUserAuthSnapshotProvider accounts, RegistryContext context,
        string userId, CancellationToken ct = default)
    {
        var owners = await context.Organizations.AsNoTracking()
            .Where(o => o.OwnerId != null && o.Users.Any(u => u.UserId == userId))
            .Select(o => o.OwnerId!)
            .Distinct()
            .ToListAsync(ct);

        foreach (var owner in owners)
            if ((await accounts.GetAsync(owner)).HasTeam)
                return true;

        return false;
    }
}
