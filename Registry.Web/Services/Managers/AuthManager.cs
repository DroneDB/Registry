using System;
using System.ComponentModel;
using System.Linq;
using System.Security.Claims;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Services.ShareLinks;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Managers;

/// <summary>
/// Main authorization manager implementing IAuthManager interface
/// </summary>
public class AuthManager : IAuthManager
{
    private readonly UserManager<User> _usersManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IUserAuthSnapshotProvider _snapshots;
    private readonly AccessControls _access;
    private readonly IShareLinkSessions _links;

    // Request-scoped lazy cache for current user (AuthManager is Scoped)
    private readonly Lazy<Task<User?>> _currentUserLazy;

    public AuthManager(
        UserManager<User> usersManager,
        IHttpContextAccessor httpContextAccessor,
        IUserAuthSnapshotProvider snapshots,
        AccessControls access,
        IShareLinkSessions links)
    {
        _usersManager = usersManager;
        _httpContextAccessor = httpContextAccessor;
        _snapshots = snapshots;
        _access = access;
        _links = links;

        // Initialize lazy - evaluated once per request (AuthManager is Scoped)
        _currentUserLazy = new Lazy<Task<User?>>(LoadCurrentUserAsync);
        _currentUserIdLazy = new Lazy<Task<string?>>(LoadCurrentUserIdAsync);
    }

    // Request-scoped lazy cache for the id of the current user (null when anonymous)
    private readonly Lazy<Task<string?>> _currentUserIdLazy;

    private string? CurrentUserIdClaim => _httpContextAccessor.HttpContext?.User.Claims
        .FirstOrDefault(c => c.Type == ClaimTypes.Name)?.Value;

    private async Task<User?> LoadCurrentUserAsync()
    {
        var userId = CurrentUserIdClaim;
        return userId == null ? null : await _usersManager.FindByIdAsync(userId);
    }

    // Access checks only need the id: resolved from the token and the cached snapshot, so a
    // request does not load the user. A token of a deleted user is anonymous, as in
    // GetCurrentUser().
    private async Task<string?> LoadCurrentUserIdAsync()
    {
        var userId = CurrentUserIdClaim;
        return userId != null && (await _snapshots.GetAsync(userId)).Exists ? userId : null;
    }

    public Task<User?> GetCurrentUser() => _currentUserLazy.Value;

    public Task<string?> GetCurrentUserId() => _currentUserIdLazy.Value;

    public async Task<string> SafeGetCurrentUserName()
    {
        return (await GetCurrentUser())?.UserName ?? MagicStrings.AnonymousUserName;
    }

    public async Task<bool> IsUserInRole(string roleName)
    {
        var currentUser = await GetCurrentUser();
        return currentUser != null && await _usersManager.IsInRoleAsync(currentUser, roleName);
    }

    public async Task<bool> IsUserAdmin()
    {
        var userId = await _currentUserIdLazy.Value;
        return userId != null && (await _snapshots.GetAsync(userId)).IsAdmin;
    }

    public async Task<bool> IsOwnerOrAdmin(Organization org)
        => await _access.Resource.HasElevatedPrivileges(await _currentUserIdLazy.Value, org.OwnerId);

    public async Task<bool> IsOwnerOrAdmin(Dataset ds)
        => await _access.Resource.HasElevatedPrivileges(await _currentUserIdLazy.Value, ds.Organization.OwnerId);

    public async Task<bool> UserExists(string userId)
    {
        return await _usersManager.FindByIdAsync(userId) != null;
    }

    public async Task<bool> RequestAccess<T>(T obj, AccessType access) where T : IRequestAccess
    {
        return await RequestAccessById(obj, access, await _currentUserIdLazy.Value);
    }

    public async Task<bool> RequestAccess<T>(T obj, PermissionAction action) where T : IRequestAccess
    {
        ArgumentNullException.ThrowIfNull(obj);
        ArgumentNullException.ThrowIfNull(action);

        var userId = await _currentUserIdLazy.Value;

        // The row says what it is done on: an action of the other scope is a mistake of the caller, not a refusal
        return (obj, action.Scope) switch
        {
            (Organization organization, PermissionScope.Organization) =>
                await _access.Organization.CanAccessOrganization(organization, action, userId),
            (Dataset dataset, PermissionScope.Dataset) =>
                await CanAccessDataset(dataset, action.Capability, userId),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action.Id,
                $"The action is done on a {action.Scope.ToString().ToLowerInvariant()}, not on a {typeof(T).Name}")
        };
    }

    public async Task<bool> IsCurrentUserDeactivated()
    {
        var userId = await _currentUserIdLazy.Value;
        return await _access.Resource.IsUserDeactivated(userId);
    }

    public async Task<bool> IsCurrentUserGuest()
    {
        var userId = await _currentUserIdLazy.Value;
        return userId != null && (await _snapshots.GetAsync(userId)).IsGuest;
    }

    public Task<bool> IsOwnerActive(string? ownerId) => _access.Organization.IsOwnerActive(ownerId);

    public async Task<bool> CanListOrganizations(User? user)
    {
        // User can list organizations if it's not null and not deactivated
        return user != null && !await _access.Resource.IsUserDeactivated(user.Id);
    }

    public async Task<bool> CanRefreshToken(User? user)
    {
        // Read the identity store, not the snapshot: a refresh extends the token's life
        return user != null && !await _usersManager.IsInRoleAsync(user, ApplicationDbContext.DeactivatedRoleName) &&
               await _access.Resource.MayStaySignedIn(user.Id);
    }

    private async Task<bool> RequestAccessById<T>(T obj, AccessType access, string? userId) where T : IRequestAccess
    {
        ArgumentNullException.ThrowIfNull(obj);

        return obj switch
        {
            Organization organization => await _access.Organization.CanAccessOrganization(organization, access, userId),
            Dataset dataset => access == AccessType.Read
                ? await CanReadDataset(dataset, userId)
                : await _access.Dataset.CanAccessDataset(dataset, access, userId),
            _ => throw new InvalidEnumArgumentException($"Not supported type {typeof(T)}")
        };
    }

    private Task<bool> CanAccessDataset(Dataset dataset, Capability capability, string? userId) =>
        capability == Capability.Read
            ? CanReadDataset(dataset, userId)
            : _access.Dataset.CanAccessDataset(dataset, capability, userId);

    // A share link only adds a read: the rule of the account first, and the link only where that refuses
    private async Task<bool> CanReadDataset(Dataset dataset, string? userId) =>
        await _access.Dataset.CanAccessDataset(dataset, Capability.Read, userId) ||
        await LinkOfAsync(dataset, userId) != null;

    // The link of the session of the request that reads the dataset; a deactivated account gets nothing from it
    private async Task<ShareLinkSnapshot?> LinkOfAsync(Dataset dataset, string? userId) =>
        await _access.Resource.IsUserDeactivated(userId) ? null : await _links.FindAsync(dataset);

    public async Task<ShareLinkSnapshot?> GetSharedLinkAccess(Dataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);

        var userId = await _currentUserIdLazy.Value;
        return await _access.Dataset.CanAccessDataset(dataset, Capability.Read, userId)
            ? null
            : await LinkOfAsync(dataset, userId);
    }

    public async Task<DatasetPermissionsDto> GetDatasetPermissions(Dataset dataset)
    {
        var userId = await _currentUserIdLazy.Value;

        return new DatasetPermissionsDto
        {
            CanRead = await CanReadDataset(dataset, userId),
            CanWrite = await CanAccessDataset(dataset, Capability.Write, userId),
            CanDelete = await CanAccessDataset(dataset, Capability.Delete, userId)
        };
    }

    public async Task<bool> CanListDataset(Dataset dataset) =>
        await CanListDataset(dataset, await _currentUserIdLazy.Value);

    public Task<bool> CanListDataset(Dataset dataset, string? userId) =>
        _access.Dataset.CanListDataset(dataset, userId);

    public Task ReadAccountsNowAsync(IReadOnlyCollection<string> userIds) => _snapshots.ReadNowAsync(userIds);

    public Task<bool> IsReadableAnonymously(Dataset dataset) =>
        _access.Dataset.CanAccessDataset(dataset, Capability.Read, userId: null);
}

// Enum for different access levels
public enum AccessType
{
    Read = 0,
    Write = 1,
    Delete = 2
}


