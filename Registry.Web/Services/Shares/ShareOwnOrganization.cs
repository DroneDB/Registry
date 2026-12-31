using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Shares;

/// <summary>The organization a share that names none goes to: the user's default one, created when it is missing.</summary>
public sealed class ShareOwnOrganization
{
    private readonly RegistryContext _context;
    private readonly IOrganizationsManager _organizationsManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly ILogger<ShareOwnOrganization> _logger;

    public ShareOwnOrganization(RegistryContext context, IOrganizationsManager organizationsManager,
        IUserAuthSnapshotProvider accounts, ILogger<ShareOwnOrganization> logger)
    {
        _context = context;
        _organizationsManager = organizationsManager;
        _accounts = accounts;
        _logger = logger;
    }

    /// <summary>
    /// The slug of the default organization of <paramref name="user"/>. A guest has none, and none is made for them.
    /// <paramref name="beforeWrite"/> runs after that check and before anything is created.
    /// </summary>
    /// <exception cref="ForbiddenException">The user has no plan.</exception>
    public async Task<string> SlugForAsync(User user, Func<Task> beforeWrite)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(beforeWrite);

        if ((await _accounts.GetAsync(user.Id)).IsGuest)
            throw new ForbiddenException("Your account has no plan: choose the organization to share into");

        await beforeWrite();

        var userOrganization = await FindAsync(user.Id, user.RequiredUserName());

        // Some idiot removed its own organization, maybe we should prevent this, btw nevermind: let's take care of it
        if (userOrganization != null)
            return userOrganization.Slug;

        var addedSlug = (await _organizationsManager.AddUserDefaultAsync(user.Id, user.RequiredUserName())).Slug;

        _logger.LogInformation("No default user organization found, added a new one: '{OrgSlug}'", addedSlug);

        return (await _context.Organizations.FirstAsync(item => item.Slug == addedSlug)).Slug;
    }

    /// <summary>
    /// The default organization of a user: one the user owns whose slug is the slug of the user name, of the current
    /// rule or of the former one (an organization made before FR-ORG-14 keeps its slug), or one of them with the suffix
    /// "-&lt;n&gt;" a taken slug gets; the closest match, then the oldest. When no slug matches, the oldest one the user
    /// owns whose name is the user name, in any letter case (an organization can have a slug that does not come from it).
    /// </summary>
    private async Task<Organization?> FindAsync(string userId, string userName)
    {
        var owned = await _context.Organizations.Where(item => item.OwnerId == userId).ToListAsync();

        return owned
            .Select(item => (Organization: item, Rank: Extenders.DefaultOrganizationSlugRank(item.Slug, userName)))
            .Where(match => match.Rank != null)
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.Organization.CreationDate)
            .Select(match => match.Organization)
            .FirstOrDefault()
            ?? owned
                .Where(item => string.Equals(item.Name, userName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.CreationDate)
                .FirstOrDefault();
    }
}
