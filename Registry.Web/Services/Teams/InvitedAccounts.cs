using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Teams;

/// <summary>
/// What a new account for an invited address needs: a password that follows the rules, a user name that no user of this
/// server has (a new account never takes one) and, on a server with the accounts of a website, the account there.
/// </summary>
public sealed class InvitedAccounts
{
    /// <summary>The member of the request that a refused password is told at.</summary>
    private const string NewPasswordField = "newPassword";

    // The most times the website is asked for another user name
    private const int MaxNameTries = 10;

    // The longest name the website stores is 60; room is left for what is added to a taken one
    private const int MaxNameBase = 50;

    private readonly UserManager<User> _userManager;
    private readonly IAccountService _accountService;
    private readonly IPasswordPolicyValidator _passwords;
    private readonly IdentityProviderOptions _identity;
    private readonly ILogger<InvitedAccounts> _logger;

    public InvitedAccounts(UserManager<User> userManager, IAccountService accountService,
        IPasswordPolicyValidator passwords, IOptions<IdentityProviderOptions> identity, ILogger<InvitedAccounts> logger)
    {
        _userManager = userManager;
        _accountService = accountService;
        _passwords = passwords;
        _identity = identity.Value;
        _logger = logger;
    }

    /// <summary>Refuses a password that the rules of this server do not take.</summary>
    /// <exception cref="InvalidFieldException">The password is refused.</exception>
    public void EnsurePassword(string password)
    {
        var policy = _passwords.Validate(password);
        if (password.Length == 0 || !policy.IsValid)
            throw new InvalidFieldException(NewPasswordField, password.Length == 0
                ? "Enter a password"
                : "Password does not meet the requirements: " + string.Join("; ", policy.Errors));
    }

    /// <summary>The users of this server with the address, two at most: enough to tell none, one and more.</summary>
    public async Task<List<User>> UsersWithAddressAsync(string email)
    {
        var normalized = _userManager.NormalizeEmail(email);
        return await _userManager.Users.Where(u => u.NormalizedEmail == normalized).Take(2).ToListAsync();
    }

    /// <summary>A user name for <paramref name="email"/> that no user of this server has.</summary>
    public async Task<string> FreeUserNameAsync(string email)
    {
        foreach (var name in Names(email))
            if (await IsFreeAsync(name))
                return name;

        throw NoFreeName();
    }

    /// <summary>Makes the account of <paramref name="email"/> on the website, under a name that is free on both.</summary>
    /// <returns>The user name.</returns>
    /// <exception cref="CodedRefusalException">The address has an account there.</exception>
    /// <exception cref="TransientException">The website cannot answer now.</exception>
    public async Task<string> CreateWebsiteAccountAsync(string email, string password)
    {
        var tries = 0;
        foreach (var name in Names(email))
        {
            // A name of this server is never offered: the new account would open that user
            if (!await IsFreeAsync(name))
                continue;

            switch (await _accountService.CreateAsync(email, name, password))
            {
                case AccountCreation.Created:
                    _logger.LogInformation("The account service made the account of an invited person, user {UserName}",
                        name);
                    return name;
                case AccountCreation.EmailExists:
                    throw InvitationRefusals.AccountExists();
                case AccountCreation.EmailRefused:
                    throw new BadRequestException("No account can be made for this address");
                case AccountCreation.PasswordRefused:
                    throw new InvalidFieldException(NewPasswordField, "This password is not accepted: choose another");
            }

            if (++tries == MaxNameTries)
                break;
        }

        _logger.LogError("The account service refused {Count} user names", tries);
        throw NoFreeName();
    }

    private static ConflictException NoFreeName() => new("No user name is free for this address");

    private async Task<bool> IsFreeAsync(string userName) =>
        userName != MagicStrings.AnonymousUserName &&
        !string.Equals(userName, _identity.DefaultAdmin?.UserName, StringComparison.OrdinalIgnoreCase) &&
        await _userManager.FindByNameAsync(userName) == null;

    // From the part before the @: as it is, then with a number, then with random characters
    private static IEnumerable<string> Names(string email)
    {
        var letters = new StringBuilder();
        foreach (var c in email.AsSpan(0, email.LastIndexOf('@')))
            if (char.IsAsciiLetterOrDigit(c) && letters.Length < MaxNameBase)
                letters.Append(char.ToLowerInvariant(c));

        // The website takes no name of one character
        var name = letters.Length > 1 ? letters.ToString() : "user" + letters;

        yield return name;
        for (var i = 2; i <= 5; i++)
            yield return $"{name}{i}";
        for (var i = 0; i < 2 * MaxNameTries; i++)
            yield return name + CommonUtils.RandomString(6).ToLowerInvariant();
    }
}
