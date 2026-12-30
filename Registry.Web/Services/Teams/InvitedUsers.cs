using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The user of an acceptance in the identity database: made when there is none, and given the plan information. What an
/// existing user loses or gains here is taken back when the rest of the acceptance fails, because that is another
/// database: no one transaction covers both.
/// </summary>
public sealed class InvitedUsers
{
    private readonly InvitedAccounts _newAccounts;
    private readonly UserProvisioning _provisioning;
    private readonly ILoginManager _loginManager;
    private readonly UserRoles _roles;
    private readonly UserMetadataWriter _metadata;

    public InvitedUsers(InvitedAccounts newAccounts, UserProvisioning provisioning, ILoginManager loginManager,
        UserRoles roles, UserMetadataWriter metadata)
    {
        _newAccounts = newAccounts;
        _provisioning = provisioning;
        _loginManager = loginManager;
        _roles = roles;
        _metadata = metadata;
    }

    /// <summary>
    /// The new user of <paramref name="person"/>. It never is one that exists: the creation fails on a taken name.
    /// </summary>
    public async Task<User> CreateAsync(string email, InvitedPerson person, AccountPlan? plan)
    {
        var local = person.NewPassword != null;
        var user = new User
        {
            UserName = local ? await _newAccounts.FreeUserNameAsync(email) : person.UserName,
            // Another provider sends the address with its answer
            Email = local ? email : null
        };

        return await _provisioning.CreateFromSignInAsync(user, person.NewPassword, _loginManager.Capabilities,
            ownOrganization: plan?.State != PlanState.None);
    }

    /// <summary>
    /// Enables <paramref name="user"/> when <paramref name="deactivated"/>, stores what the provider sent and then does
    /// <paramref name="rest"/>. When a part fails, a user who existed has the stored plan information and the role of
    /// before.
    /// </summary>
    public async Task UpdateAsync(User user, InvitedPerson person, bool deactivated, Func<Task> rest)
    {
        var enabled = false;
        (Dictionary<string, object> Written, Dictionary<string, object> Previous)? metadata = null;
        try
        {
            if (deactivated)
            {
                await _roles.EnableUser(user.RequiredUserName());
                enabled = true;
            }

            if (person.Answer != null)
            {
                // Known before the sync, which can fail after it has stored the metadata
                if (person.User != null)
                    metadata = (person.Answer.Metadata ?? [], user.Metadata);

                var previous = await _provisioning.SyncFromProviderAsync(user, person.Answer.Metadata,
                    _loginManager.Capabilities.ManagesProfileExternally);
                if (person.User != null)
                    metadata = (user.Metadata, previous);
            }

            await rest();
        }
        catch
        {
            if (metadata is { } changed)
                await _metadata.RestoreAsync(user, changed.Written, changed.Previous);
            if (enabled)
                await _roles.DeactivateAgainAsync(user);
            throw;
        }
    }
}
