using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// Handles organization-specific access control
/// </summary>
public class OrganizationAccessControl : AccessControlBase
{
    public OrganizationAccessControl(IUserAuthSnapshotProvider snapshots, RegistryContext context, ILogger logger)
        : base(snapshots, context, logger)
    {
    }

    /// <summary>
    /// Whether the user may do what <paramref name="access"/> asks to the organization: the rules of
    /// <see cref="CanAccessOrganization(Organization, PermissionAction, string?)"/> for an access type that is no row of
    /// the permission matrix (a read, or a write that no matrix action names).
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public Task<bool> CanAccessOrganization(Organization org, AccessType access, string? userId)
    {
        var capability = CapabilityOf(access);
        return CanAccessOrganization(org, capability, capability == Capability.Delete, userId);
    }

    /// <summary>
    /// Whether the user may do <paramref name="action"/> to the organization. The rules that are not levels are here and
    /// apply to every action, in this order: a deactivated account, the public read, a server administrator, the owner
    /// (who is refused every Delete capability, and <see cref="PermissionMatrix.OrganizationDelete"/>, in the
    /// <c>public</c> organization), and the level of a member against the capability of the action.
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public Task<bool> CanAccessOrganization(Organization org, PermissionAction action, string? userId)
    {
        ArgumentNullException.ThrowIfNull(action);

        var deletes = action.Capability == Capability.Delete || action == PermissionMatrix.OrganizationDelete;
        return CanAccessOrganization(org, action.Capability, deletes, userId);
    }

    // deletesOrganization: the request removes what the owner may not remove from the public organization
    private async Task<bool> CanAccessOrganization(Organization org, Capability capability, bool deletesOrganization,
        string? userId)
    {
        ArgumentNullException.ThrowIfNull(org);

        var user = userId == null ? null : await Snapshots.GetAsync(userId);

        // Deactivated user check: before any other rule, the public read included
        if (user is { IsDeactivated: true })
            return false;

        // Public read: anyone, signed in or not, reads a Public organization while its owner is active (D-003)
        if (capability == Capability.Read && org.IsPublic && await IsOwnerActive(org.OwnerId))
            return true;

        // Anonymous users have no other access
        if (user == null)
            return false;

        // Admin privileges - system admins have full access
        if (user.IsAdmin)
        {
            return true;
        }

        // Owner privileges - owner always has full access (except delete on public org)
        var isOwner = org.OwnerId == userId;
        if (isOwner)
        {
            // Owner can perform any action except delete on the public organization
            return org.Slug != MagicStrings.PublicOrganizationSlug || !deletesOrganization;
        }

        // Load organization users if not already loaded
        if (org.Users == null)
            await Context.Entry(org).Collection(o => o.Users).LoadAsync();

        // Find the user's membership
        var orgUser = org.Users?.FirstOrDefault(u => u.UserId == userId);
        if (orgUser == null)
            return false;

        // Check permission level against requested capability
        return capability.IsGrantedBy((OrganizationPermissions)orgUser.Permissions);
    }
}
