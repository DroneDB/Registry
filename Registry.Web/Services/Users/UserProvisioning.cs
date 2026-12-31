using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Models.Email;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Users;

/// <summary>The local user records: created on a first login or by an administrator, synchronised with what the login provider returns.</summary>
public sealed class UserProvisioning
{
    private readonly UserManager<User> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly IPasswordPolicyValidator _passwordPolicyValidator;
    private readonly NewUserOrganization _newUserOrganization;
    private readonly ILogger<UserProvisioning> _logger;
    private readonly TimeProvider _time;
    private readonly UserMetadataWriter _metadata;

    /// <param name="time">The clock of <see cref="User.CreatedDate"/>; <see cref="TimeProvider.System"/> when null.</param>
    public UserProvisioning(UserManager<User> userManager, RoleManager<IdentityRole> roleManager,
        IPasswordPolicyValidator passwordPolicyValidator,
        NewUserOrganization newUserOrganization, UserMetadataWriter metadata, ILogger<UserProvisioning> logger,
        TimeProvider? time = null)
    {
        _metadata = metadata;
        _time = time ?? TimeProvider.System;
        _userManager = userManager;
        _roleManager = roleManager;
        _passwordPolicyValidator = passwordPolicyValidator;
        _newUserOrganization = newUserOrganization;
        _logger = logger;
    }

    /// <summary>
    /// Generates an internal password for users managed by an external identity provider.
    /// The password is never used for authentication (auth is always delegated to the provider),
    /// but ASP.NET Core Identity requires a hashed credential record in the local DB.
    /// The generated string satisfies any common Identity password policy:
    /// upper, lower, digit, non-alphanumeric, length >= 32.
    /// </summary>
    private static string GenerateExternalUserPassword()
        => "!" + CommonUtils.RandomString(29) + "Aa1";

    /// <summary>
    /// A password for a user of an external provider: never used to authenticate (the provider does), but Identity
    /// stores a hashed credential. It satisfies any common password policy.
    /// </summary>
    public string ExternalUserPassword() => GenerateExternalUserPassword();

    /// <summary>
    /// The name of the user of an accepted password sign-in: what was typed as <paramref name="typedName"/> or the name
    /// in the answer <paramref name="res"/> of the provider.
    /// </summary>
    public async Task<string> PasswordSignInNameAsync(string typedName, LoginResultDto res)
    {
        // A match by e-mail always comes with the user name of the provider: the typed name is an address
        if (res.MatchedByEmail)
            return res.UserName!;

        // The typed name is kept only for the user of exactly that name, letter case included. An external website can
        // delete the characters it does not store, capitals included: the owner of its account "ike1" types "Mike1" and
        // is accepted as ike1, and a lookup that ignores case would open the user "mike1" of somebody else
        var typed = await _userManager.FindByNameAsync(typedName);
        if (string.Equals(typed?.UserName, typedName, StringComparison.Ordinal))
            return typedName;

        return string.IsNullOrWhiteSpace(res.UserName) ? typedName : res.UserName;
    }

    /// <summary>
    /// Creates <paramref name="user"/>, whom the provider accepts or is about to hold. A provider that manages
    /// passwords here keeps <paramref name="password"/>; for another one (LDAP, a website) a random one is stored, which
    /// authenticates nobody.
    /// </summary>
    public Task<User> CreateFromSignInAsync(User user, string? password, AuthProviderCapabilities capabilities,
        bool ownOrganization) =>
        CreateAsync(user,
            password != null && capabilities.SupportsPasswordChange ? password : ExternalUserPassword(),
            ownOrganization: ownOrganization);

    /// <summary>
    /// Stores the metadata the login provider returned for <paramref name="user"/>, saving only when it
    /// changed. A provider may return none: <see cref="User.Metadata"/> stores null as empty. It takes the lock of the
    /// user's writes (<see cref="UserMetadataWriter.LockAsync"/>) for itself. When the roles cannot be stored, the
    /// metadata of before is put back.
    /// </summary>
    /// <param name="user">The user who signed in.</param>
    /// <param name="metadata">What the provider returned.</param>
    /// <param name="managesProfile">
    /// The provider owns the profile (<see cref="AuthProviderCapabilities.ManagesProfileExternally"/>): the e-mail
    /// address in the metadata becomes the address of the user. The local provider returns the stored metadata, which
    /// says nothing about the address an administrator gave the user.
    /// </param>
    /// <param name="askedAt">
    /// <see cref="LoginResultDto.AskedAt"/> of the answer: a plan and a storage quota that the provider sent by itself
    /// since then are newer than those of the answer, and stay.
    /// </param>
    /// <returns>The metadata that was stored until now.</returns>
    public async Task<Dictionary<string, object>> SyncFromProviderAsync(User user, Dictionary<string, object>? metadata,
        bool managesProfile, long? askedAt = null)
    {
        // The local provider answers with the stored metadata itself: after the user is read again under the lock it
        // must not be written back over what was saved meanwhile
        var answeredWithStored = ReferenceEquals(metadata, user.Metadata);

        using var writes = await _metadata.LockAsync(user);

        var previous = user.Metadata;
        if (!answeredWithStored)
            user.Metadata = UserMetadataWriter.PlanSentSince(user, askedAt)
                ? WithStoredPlan(metadata, previous)
                : metadata;

        var emailChanged = managesProfile && SyncEmail(user);

        if (emailChanged || !previous.IsSameAs(user.Metadata))
            await _metadata.SaveAsync(user, previous);

        try
        {
            await SyncRolesAsync(user);
        }
        catch
        {
            var written = user.Metadata;
            user.Metadata = previous;
            await _metadata.SaveAsync(user, written);
            throw;
        }

        return previous;
    }

    // The answer with the plan and the quota that are stored, where they are
    private static Dictionary<string, object> WithStoredPlan(Dictionary<string, object>? answer,
        Dictionary<string, object> stored)
    {
        var merged = new Dictionary<string, object>(answer ?? []);
        foreach (var key in new[] { AccountPlan.MetadataKey, MagicStrings.MaxStorageKey })
            if (stored.TryGetValue(key, out var value))
                merged[key] = value;
        return merged;
    }

    /// <summary>The length of the address column: a longer address must not make the sign-in fail.</summary>
    private const int MaxEmailLength = 256;

    /// <summary>
    /// Takes the address from the metadata of <paramref name="user"/>. A provider that sends none, or a blank one (a
    /// directory without the attribute), changes nothing; an address that cannot be written to is skipped.
    /// </summary>
    /// <returns>Whether the address changed.</returns>
    private bool SyncEmail(User user)
    {
        var email = (user.Metadata.SafeGetValue(MagicStrings.EmailKey) as string)?.Trim();

        if (string.IsNullOrEmpty(email) || string.Equals(email, user.Email, StringComparison.Ordinal))
            return false;

        if (email.Length > MaxEmailLength || !EmailAddress.IsValid(email))
        {
            _logger.LogWarning("The login provider sent an invalid e-mail address for user {UserName}: the stored one is kept",
                user.UserName);
            return false;
        }

        user.Email = email;
        user.NormalizedEmail = _userManager.NormalizeEmail(email);
        return true;
    }

    /// <summary>Applies the roles listed in the metadata of <paramref name="user"/> (none listed: unchanged).</summary>
    /// <remarks>The role <c>deactivated</c> is neither added nor removed: only disable and enable change it (D-043).</remarks>
    public async Task SyncRolesAsync(User user)
    {
        var roles = MetadataRoles(user.Metadata);
        if (roles == null)
            return;

        // Remove all pre-existing roles but 'deactivated': only the disable and enable endpoints change it (D-043)
        var userRoles = await _userManager.GetRolesAsync(user);
        foreach (var role in userRoles.Where(r => !SystemRoles.IsDeactivated(r)))
            await _userManager.RemoveFromRoleAsync(user, role);

        var edited = false;

        // Sync roles
        foreach (var role in roles.Where(r => !SystemRoles.IsDeactivated(r)))
        {
            // Create missing roles
            if (!await _roleManager.RoleExistsAsync(role))
                await _roleManager.CreateAsync(new IdentityRole { Name = role });

            // Skip if already in this role
            if (await _userManager.IsInRoleAsync(user, role)) continue;

            await _userManager.AddToRoleAsync(user, role);
            edited = true;
        }

        if (edited)
            await _metadata.SaveUserAsync(user);
    }

    /// <summary>The roles listed in user metadata (its <c>roles</c> key); null when none are listed.</summary>
    /// <returns>The role names, or null.</returns>
    public static string[]? MetadataRoles(Dictionary<string, object>? metadata) =>
        metadata?.SafeGetValue("roles") switch
        {
            string[] names => names,
            IEnumerable<object> values => values.OfType<string>().ToArray(),
            _ => null
        };

    /// <summary>
    /// The roles listed in metadata as a request sends it: also a JSON array (the request body), which is stored and
    /// read back as a list, so it is the list the next sync applies.
    /// </summary>
    /// <returns>The role names, or null.</returns>
    public static string[]? RequestedMetadataRoles(Dictionary<string, object>? metadata) =>
        metadata?.SafeGetValue("roles") is JsonElement { ValueKind: JsonValueKind.Array } array
            ? [.. array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)]
            : MetadataRoles(metadata);

    /// <summary>
    /// Refuses a role list that would give <paramref name="user"/> (null: a user being created) the role
    /// <c>deactivated</c>: only the disable endpoint adds it (D-043). A list that names it for a user who already has
    /// it adds nothing, and is accepted.
    /// </summary>
    /// <exception cref="BadRequestException">The list would add <c>deactivated</c>.</exception>
    public async Task RefuseDeactivatedAsync(User? user, IEnumerable<string>? roles)
    {
        if (roles == null || !roles.Any(SystemRoles.IsDeactivated))
            return;

        if (user != null && await _userManager.IsInRoleAsync(user, ApplicationDbContext.DeactivatedRoleName))
            return;

        throw new BadRequestException(SystemRoles.DeactivatedInRoleListMessage);
    }

    /// <summary>
    /// Creates <paramref name="user"/> (password policy, roles that must exist, the default organization when enabled),
    /// with the time of its creation (<see cref="User.CreatedDate"/>, now in UTC unless the caller gave one).
    /// <paramref name="ownOrganization"/> is false for a user without a plan, who gets no organization.
    /// </summary>
    public async Task<User> CreateAsync(User user, string password, string[]? roles = null, bool ownOrganization = true)
    {
        await RefuseDeactivatedAsync(null, roles);
        await ValidateRoles(roles);

        // Validate password against policy (applies to all user creation)
        var policyResult = _passwordPolicyValidator.Validate(password);
        if (!policyResult.IsValid)
            throw new BadRequestException("Password does not meet the requirements: " +
                                          string.Join("; ", policyResult.Errors));

        user.CreatedDate ??= _time.GetUtcNow().UtcDateTime;
        var res = await _userManager.CreateAsync(user, password);

        if (!res.Succeeded)
        {
            var errors = string.Join(";", res.Errors.Select(item => $"{item.Code} - {item.Description}"));
            _logger.LogWarning("Errors in creating user: {Errors}", errors);

            throw new BadRequestException("Error in creating user");
        }

        if (ownOrganization)
            await _newUserOrganization.AddForAsync(user);

        await AddUserToRoles(user, roles);

        return user;
    }

    private async Task AddUserToRoles(User user, string[]? roles)
    {
        // Add user roles
        if (roles != null && roles.Length != 0)
        {
            foreach (var role in roles)
                await _userManager.AddToRoleAsync(user, role);
        }
    }

    /// <summary>Refuses a role list that names a role that does not exist (Identity would throw when it assigns it).</summary>
    /// <exception cref="BadRequestException">A role does not exist.</exception>
    public async Task ValidateRoles(IReadOnlyCollection<string>? roles)
    {
        if (roles == null || roles.Count == 0)
            return;

        foreach (var role in roles)
        {
            if (string.IsNullOrWhiteSpace(role) || !await _roleManager.RoleExistsAsync(role))
                throw new BadRequestException($"Role {role} does not exist");
        }
    }
}
