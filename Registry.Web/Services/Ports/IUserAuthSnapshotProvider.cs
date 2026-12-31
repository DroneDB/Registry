using System.Collections.Generic;
using System.Threading.Tasks;
using Registry.Web.Models;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Ports;

/// <summary>
/// Identity facts that authorization checks need about one user.
/// </summary>
/// <param name="Exists">The user exists in the identity store.</param>
/// <param name="UserName">User name (null when the user does not exist).</param>
/// <param name="IsAdmin">The user has the admin role.</param>
/// <param name="IsDeactivated">The user has the deactivated role.</param>
/// <param name="SecurityStamp">The Identity security stamp, which a password change replaces (null when the user does not exist).</param>
public sealed record UserAuthSnapshot(bool Exists, string? UserName, bool IsAdmin, bool IsDeactivated, string? SecurityStamp = null)
{
    public static readonly UserAuthSnapshot Missing = new(false, null, false, false);

    /// <summary>The plan in force for the user, read once when the snapshot is made.</summary>
    public AccountPlan Plan { get; init; } = AccountPlan.Unlimited;

    /// <summary>The user exists and is not deactivated.</summary>
    public bool IsActive => Exists && !IsDeactivated;

    /// <summary>
    /// The account works: active, and an administrator of the server or not without a plan. It opens its organizations
    /// to itself, and its public data and share links to others.
    /// </summary>
    public bool HasService => IsActive && (IsAdmin || Plan.State != PlanState.None);

    /// <summary>The account may work with other people: it has service and its plan has a team.</summary>
    public bool HasTeam => HasService && Plan.HasTeam;

    /// <summary>
    /// Other people see the brand of the account: it has service and its plan has branding, which a trial does not give
    /// yet.
    /// </summary>
    public bool HasBrand => HasService && Plan.Branding && !Plan.Trial;

    /// <summary>The account may use its custom subdomain: a site shows its brand, so it needs the brand too.</summary>
    public bool HasSite => HasBrand && Plan.Subdomain;

    /// <summary>A guest: a user without a plan, who only works in the organizations of others.</summary>
    public bool IsGuest => !IsAdmin && Plan.State == PlanState.None;
}

/// <summary>
/// Source of <see cref="UserAuthSnapshot"/>s for authorization. Snapshots are cached across
/// requests (AppSettings.AuthorizationCacheExpiration) and invalidated when the identity
/// store changes the user's roles or metadata, or deletes the user.
/// </summary>
public interface IUserAuthSnapshotProvider
{
    Task<UserAuthSnapshot> GetAsync(string userId);

    /// <summary>
    /// Reads these users from the identity store now, whatever is cached, and answers with what was read for the rest of
    /// the scope. For an answer that is itself kept: it must be no older than the answer, also when another host changed
    /// a plan. A provider that caches nothing has nothing to do.
    /// </summary>
    Task ReadNowAsync(IReadOnlyCollection<string> userIds) => Task.CompletedTask;
}
