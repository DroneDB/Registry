using System;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Identity;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.OrganizationAssets;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;

namespace Registry.Web.Test.Support;

/// <summary>
/// An <see cref="OrganizationsManager"/> over its collaborators, for tests that build it by hand (the manager
/// takes the services it was split into; this wires them the way the container does).
/// </summary>
public static class TestOrganizations
{
    public static OrganizationsManager Create(IAuthManager authManager, IDatasetAccessResolver access,
        RegistryContext context, IDatasetResolver datasets, IDatasetsManager datasetsManager,
        ApplicationDbContext appContext, IOptions<AccountOptions> accounts, OrganizationMembershipService memberships,
        IDdbManager? ddbManager = null, IUserAuthSnapshotProvider? snapshots = null)
    {
        // Without one, the plans take nothing from anybody
        snapshots ??= TestAuth.FullService();
        var assets = new OrganizationAssetStore(Mock.Of<IFileSystem>(),
            Microsoft.Extensions.Options.Options.Create(new StorageOptions()), NullLogger<OrganizationAssetStore>.Instance);
        var queries = new OrganizationQueries(authManager, access, context, appContext, ddbManager ?? Mock.Of<IDdbManager>(),
            new OrganizationLooks(new OrganizationLogoLinks(assets), TestBrands.None(context)), snapshots);
        return new OrganizationsManager(
            queries,
            new OrganizationCommands(authManager, access, context, datasets, datasetsManager, queries, assets),
            new OrganizationMerger(authManager, memberships, context, datasets, datasetsManager,
                assets, NullLogger<OrganizationMerger>.Instance),
            new OrganizationMembers(authManager, memberships, appContext, accounts,
                new OrganizationRights(authManager, context, datasets, access, snapshots),
                new TeamSeats(context, appContext, snapshots, TimeProvider.System), TestAuth.Identity(false)));
    }

    /// <summary>The service of the member rows over <paramref name="context"/>, with no limit of any plan.</summary>
    public static OrganizationMembershipService Memberships(RegistryContext context, ApplicationDbContext appContext) =>
        new(context, appContext, new UpperInvariantLookupNormalizer(),
            new TeamSeats(context, appContext, TestAuth.FullService(), TimeProvider.System),
            new AccountActivityLog(context, TimeProvider.System), NullLogger<OrganizationMembershipService>.Instance);
}
