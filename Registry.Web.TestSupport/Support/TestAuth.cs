using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Test.Support;

/// <summary>The access rules as the application composes them, over the doubles of a test.</summary>
public static class TestAuth
{
    /// <summary>An <see cref="AuthManager"/>; without <paramref name="links"/> no request has a link session.</summary>
    public static AuthManager Manager(UserManager<User> users, IHttpContextAccessor http, IDdbManager ddbManager,
        RegistryContext context, ILogger<AuthManager> logger, ICacheManager cacheManager,
        IUserAuthSnapshotProvider snapshots, IShareLinkSessions? links = null) =>
        new(users, http, snapshots, new AccessControls(snapshots, context, logger, ddbManager, cacheManager),
            links ?? Mock.Of<IShareLinkSessions>());

    /// <summary>The identity settings of a server, with or without a sign-in service that sends plans.</summary>
    public static IOptions<IdentityProviderOptions> Identity(bool sendsPlans = false) =>
        Microsoft.Extensions.Options.Options.Create(new IdentityProviderOptions
        {
            ExternalAuthSendsPlans = sendsPlans, ExternalAuthUrl = sendsPlans ? "https://login.example/auth" : null
        });

    /// <summary>
    /// The snapshots of the users of <paramref name="users"/>, kept in <paramref name="cache"/>; without one, a new
    /// snapshot is made by each provider.
    /// </summary>
    public static UserAuthSnapshotProvider Snapshots(UserManager<User> users, UserAuthSnapshotCache? cache = null,
        bool sendsPlans = false) =>
        new(users, cache ?? NoSnapshotCache(), Identity(sendsPlans));

    /// <summary>
    /// For a test of something else than the access rules: every user exists, is active, and has a plan with every
    /// feature.
    /// </summary>
    public static IUserAuthSnapshotProvider FullService() => new EveryUserServed();

    /// <summary>The writer of the user metadata saved through <paramref name="context"/>.</summary>
    public static UserMetadataWriter MetadataWriter(ApplicationDbContext context,
        UserAuthSnapshotCache? snapshots = null, IDatasetListingInvalidator? listings = null) =>
        new(context, snapshots ?? NoSnapshotCache(), listings ?? Mock.Of<IDatasetListingInvalidator>());

    private static UserAuthSnapshotCache NoSnapshotCache() =>
        new(new MemoryCache(new MemoryCacheOptions()), TimeSpan.Zero);

    private sealed class EveryUserServed : IUserAuthSnapshotProvider
    {
        public Task<UserAuthSnapshot> GetAsync(string userId) =>
            Task.FromResult(new UserAuthSnapshot(true, userId, false, false));
    }
}
