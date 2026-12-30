using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Moq;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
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
}
