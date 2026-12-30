using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// Handles dataset-specific access control
/// </summary>
public class DatasetAccessControl : AccessControlBase
{
    private readonly IDdbManager _ddbManager;
    private readonly ICacheManager _cacheManager;

    public DatasetAccessControl(IUserAuthSnapshotProvider snapshots, RegistryContext context, ILogger logger, IDdbManager ddbManager, ICacheManager cacheManager)
        : base(snapshots, context, logger)
    {
        _ddbManager = ddbManager;
        _cacheManager = cacheManager;
    }

    /// <summary>
    /// Gets dataset visibility from cache
    /// </summary>
    /// <param name="dataset">The dataset to get visibility for</param>
    /// <returns>The visibility value from cache</returns>
    private async Task<Visibility> GetDatasetVisibilityFromCache(Dataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var org = dataset.Organization;

        var visibility = await _cacheManager.GetDatasetVisibilityAsync(org.Slug, dataset.InternalRef, _ddbManager);

        if (visibility == null)
        {
            Logger.LogWarning("Invalid visibility cache data for dataset {OrgSlug}/{DatasetSlug}, defaulting to Private",
                org.Slug, dataset.Slug);
            return Visibility.Private;
        }

        Logger.LogDebug("Dataset {OrgSlug}/{DatasetSlug} visibility from cache: {Visibility}",
            org.Slug, dataset.Slug, visibility.Value);

        return visibility.Value;
    }

    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public Task<bool> CanAccessDataset(Dataset dataset, AccessType access, string? userId) =>
        CanAccessDataset(dataset, CapabilityOf(access), userId);

    /// <summary>
    /// Whether the user has <paramref name="capability"/> on the dataset: the rules that are not levels (a deactivated
    /// account, the public and unlisted read, a server administrator, the owner) and then the level of a member. Every
    /// dataset action of the permission matrix is checked by its capability alone.
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public async Task<bool> CanAccessDataset(Dataset dataset, Capability capability, string? userId) =>
        await CanAccess(dataset, await GetDatasetVisibilityFromCache(dataset), capability, userId);

    /// <summary>
    /// Whether a listing of datasets (the datasets of an organization, their map, the STAC catalog) shows
    /// <paramref name="dataset"/> to the user. Anyone with its link reads an unlisted dataset, so a listing that
    /// showed it to everyone who can read it would hand that link out: an unlisted dataset is listed as a private
    /// one is, to the owner of its organization, its members and the administrators only. The other datasets are
    /// listed to whoever can read them.
    /// </summary>
    /// <param name="userId">Id of an existing user, or null for anonymous access</param>
    public async Task<bool> CanListDataset(Dataset dataset, string? userId)
    {
        var visibility = await GetDatasetVisibilityFromCache(dataset);
        return await CanAccess(dataset, visibility == Visibility.Unlisted ? Visibility.Private : visibility,
            Capability.Read, userId);
    }

    private async Task<bool> CanAccess(Dataset dataset, Visibility visibility, Capability capability, string? userId)
    {
        var org = dataset.Organization;
        var isPublicOrUnlisted = visibility is Visibility.Public or Visibility.Unlisted;

        // Anonymous access check
        if (userId == null)
        {
            // Anonymous users can access only public or unlisted datasets with Read access,
            // and only while the owner has service
            if (capability != Capability.Read || !isPublicOrUnlisted) return false;

            return await IsOwnerActive(org.OwnerId);
        }

        var user = await Snapshots.GetAsync(userId);

        // Deactivated user check
        if (user.IsDeactivated)
            return false;

        // Admin privileges
        if (user.IsAdmin)
        {
            // Admin can access any dataset and perform any action
            return true;
        }

        // Owner privileges: the owner can access and modify the datasets while the account has service
        if (org.OwnerId == userId)
            return user.HasService;

        if (org.Users == null)
            await Context.Entry(org).Collection(o => o.Users).LoadAsync();

        // Organization member access, which counts only while the owner has a team
        var orgUser = org.Users?.FirstOrDefault(u => u.UserId == userId);
        var level = await Snapshots.PermissionsAsync(org.OwnerId, userId, orgUser?.Permissions);
        if (level == null)
        {
            // Non-organization members can only read public or unlisted datasets, of an owner who has service (the
            // public organization has no owner)
            return capability == Capability.Read && isPublicOrUnlisted &&
                   (org.OwnerId == null || await IsOwnerActive(org.OwnerId));
        }

        // Check permission level against requested capability
        return capability.IsGrantedBy(level.Value);
    }
}
