using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Users;

/// <summary>
/// What a plan means for an account on a server whose sign-in service sends plans (<c>ExternalAuthSendsPlans</c>): who
/// may sign in, and the own organization that a plan brings. <see cref="UserPlanUpdates"/> stores a plan between sign-ins.
/// </summary>
public sealed class UserPlans
{
    private const string NoTeamMessage =
        "Your account has no active plan or trial and is not in any team. Choose a plan on the website where you " +
        "registered, or ask for a new invitation.";

    private readonly RegistryContext _registry;
    private readonly NewUserOrganization _newUserOrganization;
    private readonly UserMetadataWriter _metadata;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly IdentityProviderOptions _identity;
    private readonly AccountOptions _options;
    private readonly ILogger<UserPlans> _logger;

    public UserPlans(RegistryContext registry, NewUserOrganization newUserOrganization,
        UserMetadataWriter metadata, IUserAuthSnapshotProvider accounts, IOptions<IdentityProviderOptions> identity,
        IOptions<AccountOptions> options, ILogger<UserPlans> logger)
    {
        _registry = registry;
        _newUserOrganization = newUserOrganization;
        _metadata = metadata;
        _accounts = accounts;
        _identity = identity.Value;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// The plan in the answer of the sign-in service about <paramref name="userName"/>, before anything is stored
    /// (<see cref="AccountPlan.Unlimited"/> on a server that takes no plans).
    /// </summary>
    public AccountPlan Received(string userName, Dictionary<string, object>? answer)
    {
        if (!_identity.ExternalAuthSendsPlans)
            return AccountPlan.Unlimited;

        var plan = AccountPlan.Stored(answer);
        if (plan.State == PlanState.Unknown)
            _logger.LogWarning("The sign-in service sent no valid plan information for user {UserName}", userName);
        else
            _logger.LogInformation("Plan information received for user {UserName}: plan {Plan}, active {Active}",
                userName, plan.Name, plan.State == PlanState.Active);

        return plan;
    }

    /// <summary>
    /// Refuses the sign-in of an account without a plan that is neither an administrator of the server (by the roles of
    /// the answer, else by the stored ones) nor a member of a team. Nothing is written.
    /// </summary>
    /// <param name="user">The user, null when the server has none of this name yet.</param>
    /// <param name="answer">The answer of the sign-in service.</param>
    /// <exception cref="NoActivePlanException">The account may not sign in.</exception>
    public async Task EnsureMaySignInWithoutPlanAsync(User? user, Dictionary<string, object>? answer)
    {
        if (await IsAdministratorAsync(user, answer))
            return;

        if (user == null || !await _accounts.IsTeamMemberAsync(_registry, user.Id))
            throw _options.EnableInvitations ? new NoActivePlanException(NoTeamMessage) : new NoActivePlanException();

        _logger.LogInformation("User {UserName} signs in as a guest", user.UserName);
    }

    /// <summary>
    /// Whether the account is an administrator of the server, by the roles in the <paramref name="answer"/> of the
    /// sign-in service, else by the stored ones.
    /// </summary>
    public async Task<bool> IsAdministratorAsync(User? user, Dictionary<string, object>? answer) =>
        UserProvisioning.MetadataRoles(answer)?.Contains(ApplicationDbContext.AdminRoleName,
            StringComparer.OrdinalIgnoreCase) ??
        user != null && (await _accounts.GetAsync(user.Id)).IsAdmin;

    /// <summary>
    /// Creates the own organization of <paramref name="user"/> when the user owns none, on a server whose sign-in
    /// service sends plans and gives new users an organization: for a user with a plan.
    /// </summary>
    public async Task EnsureOwnOrganizationAsync(User user, CancellationToken ct = default)
    {
        if (!_identity.ExternalAuthSendsPlans || !_options.EnableDefaultUserOrganization)
            return;

        // The lock of the user's writes: two requests of one user would each see no organization and make one
        using var writes = await _metadata.LockAsync(user, ct);
        if (!await _registry.Organizations.AnyAsync(o => o.OwnerId == user.Id, ct))
            await _newUserOrganization.AddForAsync(user);
    }
}
