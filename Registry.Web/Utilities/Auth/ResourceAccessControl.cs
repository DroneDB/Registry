using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// Handles resource-specific access control logic
/// </summary>
public class ResourceAccessControl : AccessControlBase
{
    public ResourceAccessControl(IUserAuthSnapshotProvider snapshots, RegistryContext context, ILogger logger)
        : base(snapshots, context, logger) { }

    /// <summary>
    /// Checks if a user has elevated privileges (admin, or owner of an account with service)
    /// </summary>
    public async Task<bool> HasElevatedPrivileges(string? userId, string? ownerId)
    {
        if (userId == null) return false;
        return ownerId == userId && await Snapshots.HasServiceAsync(userId) || await IsUserAdmin(userId);
    }

    /// <summary>
    /// Whether a session of the user may be renewed: an account without a plan keeps one only while it is a member of
    /// an organization whose owner has a team, as at sign-in.
    /// </summary>
    public async Task<bool> MayStaySignedIn(string userId) =>
        !(await Snapshots.GetAsync(userId)).IsGuest || await Snapshots.IsTeamMemberAsync(Context, userId);
}
