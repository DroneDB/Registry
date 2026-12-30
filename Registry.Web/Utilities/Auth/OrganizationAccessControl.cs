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
    /// the permission matrix (a read, or a write that no matrix action names). At the scope of an organization a delete
    /// can only be the deletion of the organization (no other row of that scope deletes), so
    /// <see cref="AccessType.Delete"/> is judged as <see cref="PermissionMatrix.OrganizationDelete"/> is for the owner
    /// of the <c>public</c> organization: refused.
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public Task<bool> CanAccessOrganization(Organization org, AccessType access, string? userId)
    {
        var capability = CapabilityOf(access);
        return CanAccessOrganization(org, capability, deletesOrganization: capability == Capability.Delete,
            publicRead: true, userId);
    }

    /// <summary>
    /// Whether the user may do <paramref name="action"/> to the organization. The rules that are not levels are here and
    /// apply to every action, in this order: a deactivated account, a server administrator, the owner
    /// (who, while the account has service, may do every action except <see cref="PermissionMatrix.OrganizationDelete"/> in the <c>public</c>
    /// organization: it keeps <see cref="PermissionMatrix.OrganizationEdit"/>,
    /// <see cref="PermissionMatrix.OrganizationManageMembers"/> and <see cref="PermissionMatrix.DatasetCreate"/>, and
    /// every action on its datasets, deletes included, which <see cref="DatasetAccessControl"/> judges), and the level of
    /// a member against the capability of the action. The public read of a public organization grants no action that is
    /// <see cref="PermissionAction.MembersOnly"/> (every action of the organization scope, such as
    /// <see cref="PermissionMatrix.TaskRead"/>): it is the read of the organization (<see cref="AccessType.Read"/>).
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public Task<bool> CanAccessOrganization(Organization org, PermissionAction action, string? userId)
    {
        ArgumentNullException.ThrowIfNull(action);

        return CanAccessOrganization(org, action.Capability,
            deletesOrganization: action == PermissionMatrix.OrganizationDelete, publicRead: !action.MembersOnly, userId);
    }

    // deletesOrganization: the request deletes the organization, which the owner of the public organization may not do.
    // publicRead: a read of a public organization is granted to anyone (the read of the organization, not an action)
    private async Task<bool> CanAccessOrganization(Organization org, Capability capability, bool deletesOrganization,
        bool publicRead, string? userId)
    {
        ArgumentNullException.ThrowIfNull(org);

        var user = userId == null ? null : await Snapshots.GetAsync(userId);

        // Deactivated user check: before any other rule, the public read included
        if (user is { IsDeactivated: true })
            return false;

        // Public read: anyone, signed in or not, reads a Public organization while its owner is active (D-003)
        if (publicRead && capability == Capability.Read && org.IsPublic && await IsOwnerActive(org.OwnerId))
            return true;

        // Anonymous users have no other access
        if (user == null)
            return false;

        // Admin privileges - system admins have full access
        if (user.IsAdmin)
        {
            return true;
        }

        // Owner privileges: the owner may do everything, except delete the public organization, while the account has
        // service
        if (org.OwnerId == userId)
            return user.HasService && (org.Slug != MagicStrings.PublicOrganizationSlug || !deletesOrganization);

        // Load organization users if not already loaded
        if (org.Users == null)
            await Context.Entry(org).Collection(o => o.Users).LoadAsync();

        // A membership counts only while the owner has a team
        var orgUser = org.Users?.FirstOrDefault(u => u.UserId == userId);
        var level = await Snapshots.PermissionsAsync(org.OwnerId, userId!, orgUser?.Permissions);

        // Check permission level against requested capability
        return level != null && capability.IsGrantedBy(level.Value);
    }
}
