using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// The three access rules <see cref="AuthManager"/> asks, built from the same snapshots and context (scoped).
/// </summary>
public sealed class AccessControls
{
    public AccessControls(IUserAuthSnapshotProvider snapshots, RegistryContext context, ILogger<AuthManager> logger,
        IDdbManager ddbManager, ICacheManager cacheManager)
    {
        Resource = new ResourceAccessControl(snapshots, context, logger);
        Organization = new OrganizationAccessControl(snapshots, context, logger);
        Dataset = new DatasetAccessControl(snapshots, context, logger, ddbManager, cacheManager);
    }

    /// <summary>The rules that hold for any resource.</summary>
    public ResourceAccessControl Resource { get; }

    /// <summary>The rules of the organizations.</summary>
    public OrganizationAccessControl Organization { get; }

    /// <summary>The rules of the datasets (the rule of the account: share links are not part of it).</summary>
    public DatasetAccessControl Dataset { get; }
}
