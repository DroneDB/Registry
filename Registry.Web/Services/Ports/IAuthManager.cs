using System.Collections.Generic;
using System.Threading.Tasks;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Managers;
using Registry.Web.Services.ShareLinks;

namespace Registry.Web.Services.Ports;

/// <summary>
/// Authorization interface (current user, roles, access control checks).
/// </summary>
public interface IAuthManager
{
    public Task<User?> GetCurrentUser();

    /// <summary>Id of the current user (null when anonymous), from the token and the cached
    /// authorization snapshot: no database query.</summary>
    public Task<string?> GetCurrentUserId();
    public Task<bool> IsUserAdmin();
    public Task<bool> IsUserInRole(string roleName);

    /// <summary>
    /// Gets the current user name or anonymous user name if not logged in
    /// </summary>
    /// <returns></returns>
    public Task<string> SafeGetCurrentUserName();

    public Task<bool> IsOwnerOrAdmin(Dataset ds);

    public Task<bool> IsOwnerOrAdmin(Organization org);

    public Task<bool> UserExists(string userId);
    public Task<bool> RequestAccess<T>(T obj, AccessType access) where T : IRequestAccess;

    /// <summary>
    /// Whether the current user may do <paramref name="action"/> to <paramref name="obj"/>, an organization or a dataset
    /// according to the scope of the row: the capability of the row against the rules of the access resolver (a
    /// deactivated account, the public read, a server administrator, the owner, the level of a member), and the rule of
    /// the row itself (the owner of the <c>public</c> organization does not delete it).
    /// </summary>
    /// <exception cref="System.ArgumentOutOfRangeException">The row is done on the other kind of resource.</exception>
    public Task<bool> RequestAccess<T>(T obj, PermissionAction action) where T : IRequestAccess;

    /// <summary>
    /// Whether the current user is signed in with an account that is deactivated: whatever it asks, its session has ended.
    /// False for an anonymous caller.
    /// </summary>
    public Task<bool> IsCurrentUserDeactivated();

    /// <summary>
    /// Whether the current user is signed in without a plan (<see cref="UserAuthSnapshot.IsGuest"/>, so never an
    /// administrator). False for an anonymous caller.
    /// </summary>
    public Task<bool> IsCurrentUserGuest();

    /// <summary>Whether <paramref name="user"/> may list organizations (false when null).</summary>
    public Task<bool> CanListOrganizations(User? user);
    public Task<bool> CanRefreshToken(User? user);

    public Task<DatasetPermissionsDto> GetDatasetPermissions(Dataset dataset);

    /// <summary>
    /// The share link through which alone the current caller reads <paramref name="dataset"/>: null when the rules of
    /// their account let them read it (a member, or anyone for a public or unlisted dataset), and when they cannot read
    /// it at all. A link only adds a read, which <see cref="RequestAccess{T}(T, AccessType)"/> and
    /// <see cref="GetDatasetPermissions"/> include; no listing and no <see cref="IsReadableAnonymously"/> sees it.
    /// </summary>
    public Task<ShareLinkSnapshot?> GetSharedLinkAccess(Dataset dataset);

    /// <summary>
    /// Whether a listing of datasets shows <paramref name="dataset"/> to the current user: they can read it and, when
    /// it is unlisted, they own its organization, are a member of it or are an administrator. Reading an
    /// unlisted dataset by its link takes <see cref="RequestAccess{T}(T, AccessType)"/>, not this.
    /// </summary>
    public Task<bool> CanListDataset(Dataset dataset);

    /// <summary>
    /// <see cref="CanListDataset(Dataset)"/> for the user <paramref name="userId"/> (null: an anonymous caller), the id
    /// of the current user taken before (<see cref="GetCurrentUserId"/>), for work that outlives the request.
    /// </summary>
    public Task<bool> CanListDataset(Dataset dataset, string? userId);

    /// <summary>
    /// <see cref="IUserAuthSnapshotProvider.ReadNowAsync"/>: what decides the access of these users is read from the
    /// store now, for an answer about to be kept.
    /// </summary>
    public Task ReadAccountsNowAsync(IReadOnlyCollection<string> userIds);

    /// <summary>
    /// Whether anyone, signed in or not, may read <paramref name="dataset"/> (the rule of an anonymous caller: it is
    /// public or unlisted and its owner has service), whoever the current user is: a response about it may then be
    /// stored by a shared cache.
    /// </summary>
    public Task<bool> IsReadableAnonymously(Dataset dataset);

    /// <summary>
    /// Whether the owner <paramref name="ownerId"/> of a resource has service (it exists, is not deactivated and is not
    /// without a plan): the rule that lets those who are not members read and list a Public organization (false for null).
    /// </summary>
    public Task<bool> IsOwnerActive(string? ownerId);
}

/// <summary>Lookups of the current user for operations that need one.</summary>
public static class AuthManagerExtensions
{
    /// <summary>
    /// The refusal of the current user, to throw: the end of the session (<see cref="SessionEndedException"/>) when the
    /// account is deactivated, whatever rule refused it, else a <see cref="ForbiddenException"/> with
    /// <paramref name="message"/>.
    /// </summary>
    public static async Task<ForbiddenException> RefusalAsync(this IAuthManager authManager, string message) =>
        await authManager.IsCurrentUserDeactivated() ? new SessionEndedException() : new ForbiddenException(message);

    /// <summary>The current user; an anonymous caller (or the token of a deleted user) is unauthorized.</summary>
    public static async Task<User> GetRequiredCurrentUser(this IAuthManager authManager) =>
        await authManager.GetCurrentUser() ?? throw new NotSignedInException();
}
