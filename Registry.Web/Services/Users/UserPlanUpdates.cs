using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Users;

/// <summary>The plan that the sign-in service sends for a user between two sign-ins (<c>PUT /users/{user}/plan</c>).</summary>
public sealed class UserPlanUpdates
{
    private readonly UserManager<User> _userManager;
    private readonly UserPlans _plans;
    private readonly UserMetadataWriter _metadata;
    private readonly IdentityProviderOptions _identity;
    private readonly ILogger<UserPlanUpdates> _logger;

    public UserPlanUpdates(UserManager<User> userManager, UserPlans plans, UserMetadataWriter metadata,
        IOptions<IdentityProviderOptions> identity, ILogger<UserPlanUpdates> logger)
    {
        _userManager = userManager;
        _plans = plans;
        _metadata = metadata;
        _identity = identity.Value;
        _logger = logger;
    }

    /// <summary>
    /// Stores the plan that the sign-in service sends for <paramref name="userName"/>, with the storage quota when it
    /// sends one. A user who had no plan and now has one gets their own organization.
    /// </summary>
    /// <param name="userName">The user.</param>
    /// <param name="plan">The plan object, as in the answer of a sign-in.</param>
    /// <param name="maxStorageMb">The storage quota in MB; absent or null keeps the stored one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="NotFoundException">The server takes no plans, or the user does not exist.</exception>
    /// <exception cref="InvalidFieldException">The plan or the quota is not valid.</exception>
    public async Task SetAsync(string userName, JsonElement plan, JsonElement maxStorageMb, CancellationToken ct = default)
    {
        // The website reads a 404 without "does not exist" as a server that takes no plans
        if (!_identity.ExternalAuthSendsPlans)
            throw new NotFoundException("Plan information is not enabled on this server");

        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new NotFoundException($"User '{userName}' does not exist");

        if (!AccountPlan.TryRead(plan, out var received))
        {
            _logger.LogWarning("Plan information for user {UserName} is not valid", user.UserName);
            throw new InvalidFieldException(AccountPlan.MetadataKey, "The plan information is not valid");
        }

        long? quota = null;
        if (maxStorageMb.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (maxStorageMb.ValueKind != JsonValueKind.Number || !maxStorageMb.TryGetInt64(out var mb) || mb < 0)
                throw new InvalidFieldException(MagicStrings.MaxStorageKey, UserAccounts.MaxStorageInvalidMessage);
            quota = mb;
        }

        bool planStarts;
        using (await _metadata.LockAsync(user, ct))
        {
            var previous = user.Metadata;
            planStarts = AccountPlan.Stored(previous).State == PlanState.None && received.State == PlanState.Active;

            var metadata = new Dictionary<string, object>(previous)
            {
                [AccountPlan.MetadataKey] = PlainValue.From(plan)!
            };
            if (quota != null)
                metadata[MagicStrings.MaxStorageKey] = quota.Value;

            user.Metadata = metadata;
            await _metadata.SaveSentPlanAsync(user, previous);
        }

        _logger.LogInformation("Plan information received for user {UserName}: plan {Plan}, active {Active}",
            user.UserName, received.Name, received.State == PlanState.Active);

        if (planStarts)
            await _plans.EnsureOwnOrganizationAsync(user, ct);
    }
}
