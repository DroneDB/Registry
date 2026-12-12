using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.HeavyTasks.Adapters;

/// <summary>
/// The role and organization allow-lists of a feature gate, as one rule for every gate that has them: a tool's
/// (<see cref="HeavyToolGating"/>) and the one of the nodes users add (<c>UserNodeAvailability</c>, <c>UserNodeAccess</c>).
/// An empty list allows everybody, so a gate that configures none changes nothing.
/// </summary>
public static class GatingAllowLists
{
    /// <summary>The role name that stands for the administrators of the instance.</summary>
    public const string AdminRole = "admin";

    /// <summary>
    /// Whether the organization <paramref name="orgSlug"/> passes <paramref name="allowedOrgs"/>: always when the list is
    /// empty, and when there is no organization to judge (null: the evaluation that is not about one organization);
    /// otherwise when the list names it, compared as a whole and without regard to letter case.
    /// </summary>
    public static bool OrgAllowed(IReadOnlyCollection<string> allowedOrgs, string? orgSlug) =>
        allowedOrgs.Count == 0 || orgSlug == null ||
        allowedOrgs.Any(o => o.Equals(orgSlug, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the current user passes <paramref name="allowedRoles"/>: always when the list is empty; otherwise when they
    /// hold one of the roles it names, <c>"admin"</c> being <see cref="IAuthManager.IsUserAdmin"/>. Blank entries are skipped.
    /// </summary>
    public static async Task<bool> RolesAllowedAsync(IReadOnlyCollection<string> allowedRoles, IAuthManager authManager)
    {
        if (allowedRoles.Count == 0)
            return true;

        foreach (var role in allowedRoles)
        {
            if (string.IsNullOrWhiteSpace(role))
                continue;

            if (role.Equals(AdminRole, StringComparison.OrdinalIgnoreCase))
            {
                if (await authManager.IsUserAdmin())
                    return true;
            }
            else if (await authManager.IsUserInRole(role))
            {
                return true;
            }
        }

        return false;
    }
}
