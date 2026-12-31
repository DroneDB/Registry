using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Loads <see cref="UserAuthSnapshot"/>s from the identity store through the shared
/// <see cref="UserAuthSnapshotCache"/>: one user lookup and two role checks on a miss,
/// nothing on a hit. Scoped: within one request a user's snapshot is read once, also when
/// the shared cache is disabled, until it is invalidated.
/// </summary>
public class UserAuthSnapshotProvider : IUserAuthSnapshotProvider
{
    private readonly UserManager<User> _userManager;
    private readonly UserAuthSnapshotCache _cache;
    private readonly IdentityProviderOptions _identity;
    private readonly Dictionary<string, (long Generation, Task<UserAuthSnapshot> Snapshot)> _scope = new();

    public UserAuthSnapshotProvider(UserManager<User> userManager, UserAuthSnapshotCache cache,
        IOptions<IdentityProviderOptions> identity)
    {
        _userManager = userManager;
        _cache = cache;
        _identity = identity.Value;
    }

    public Task<UserAuthSnapshot> GetAsync(string userId)
    {
        var generation = _cache.GenerationOf(userId);
        if (_scope.TryGetValue(userId, out var known) && known.Generation == generation)
            return known.Snapshot;

        var snapshot = _cache.GetOrLoadAsync(userId, () => LoadAsync(userId));
        _scope[userId] = (generation, snapshot);
        return snapshot;
    }

    public async Task ReadNowAsync(IReadOnlyCollection<string> userIds)
    {
        // Three queries, however many users
        var users = await _userManager.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id);
        var admins = await IdsInRoleAsync(ApplicationDbContext.AdminRoleName);
        var deactivated = await IdsInRoleAsync(ApplicationDbContext.DeactivatedRoleName);

        foreach (var id in userIds)
        {
            var snapshot = users.TryGetValue(id, out var user)
                ? Snapshot(user, admins.Contains(id), deactivated.Contains(id))
                : UserAuthSnapshot.Missing;
            _scope[id] = (_cache.GenerationOf(id), Task.FromResult(snapshot));
        }
    }

    private async Task<HashSet<string>> IdsInRoleAsync(string role) =>
        (await _userManager.GetUsersInRoleAsync(role)).Select(u => u.Id).ToHashSet();

    private async Task<UserAuthSnapshot> LoadAsync(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
            return UserAuthSnapshot.Missing;

        return Snapshot(user,
            await _userManager.IsInRoleAsync(user, ApplicationDbContext.AdminRoleName),
            await _userManager.IsInRoleAsync(user, ApplicationDbContext.DeactivatedRoleName));
    }

    private UserAuthSnapshot Snapshot(User user, bool isAdmin, bool isDeactivated) =>
        new(true, user.UserName, isAdmin, isDeactivated, user.SecurityStamp)
        {
            Plan = AccountPlan.InForce(user.Metadata, _identity.ExternalAuthSendsPlans)
        };
}
