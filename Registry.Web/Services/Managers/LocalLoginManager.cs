using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;

namespace Registry.Web.Services.Managers;

/// <summary>
/// Local (Identity-based) login implementation for <see cref="ILoginManager"/>.
/// </summary>
public class LocalLoginManager : ILoginManager
{
    private readonly UserManager<User> _userManager;
    private readonly SignInManager<User> _signInManager;
    private readonly UnknownAccountLockout _unknownNames;

    /// <summary>
    /// The hash a password is checked against for a name that is no account: made once with the configured hasher, so
    /// the check costs what the check of an account's password costs. It matches no password anyone sends.
    /// </summary>
    private static string? _decoyHash;

    public LocalLoginManager(UserManager<User> userManager, SignInManager<User> signInManager,
        UnknownAccountLockout unknownNames)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _unknownNames = unknownNames;
    }

    public AuthProviderCapabilities Capabilities => AuthProviderCapabilities.Local;

    public Task<LoginResultDto> CheckAccess(string token)
    {
        // No token login for local auth
        return Task.FromResult(new LoginResultDto
        {
            Success = false
        });
    }

    /// <summary>
    /// Checks the password under Identity's lockout: a wrong password is a failed access, the account is locked after
    /// the configured number of failures (5, for 5 minutes) and a locked account is refused with 429 and Retry-After,
    /// even with its right password, until the lockout ends; a right password clears the failures. A user name that is
    /// no account, or a deactivated one, is refused the same way (<see cref="UnknownAccountLockout"/>), after a password
    /// check of the same cost, so that neither the answer nor its time tells which accounts exist. The sign-in route
    /// also limits the attempts of each client address (SignInThrottle), which a lockout alone does not.
    /// </summary>
    /// <exception cref="TooManyRequestsException">The user name is locked out.</exception>
    public async Task<LoginResultDto> CheckAccess(string userName, string password)
    {
        var user = await _userManager.FindByNameAsync(userName);

        if (user == null || await _userManager.IsInRoleAsync(user, ApplicationDbContext.DeactivatedRoleName))
        {
            RefuseUnknown(userName, password);
            return new LoginResultDto
            {
                Success = false,
                UserName = userName
            };
        }

        var res = await _signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        if (res.IsLockedOut)
            throw TooManyRequestsException.SignInAttemptsUntil(await _userManager.GetLockoutEndDateAsync(user));

        return new LoginResultDto
        {
            Success = res.Succeeded,
            UserName = userName,
            Metadata = user.Metadata
        };
    }

    /// <summary>
    /// The wrong password of a name that is no account, in the steps of Identity's check of an account: refused while
    /// the name is locked (no password is checked then, as Identity checks none for a locked account), else a password
    /// hash is checked as for an account and the failure is counted, which may lock the name.
    /// </summary>
    /// <exception cref="TooManyRequestsException">The user name is locked out.</exception>
    private void RefuseUnknown(string userName, string password)
    {
        var name = _userManager.NormalizeName(userName) ?? string.Empty;
        if (_unknownNames.LockoutEnd(name) is { } lockedUntil)
            throw TooManyRequestsException.SignInAttemptsUntil(lockedUntil);

        var decoy = new User();
        _decoyHash ??= _userManager.PasswordHasher.HashPassword(decoy, Guid.NewGuid().ToString("N"));
        _userManager.PasswordHasher.VerifyHashedPassword(decoy, _decoyHash, password);

        if (_unknownNames.AccessFailed(name) is { } lockoutEnd)
            throw TooManyRequestsException.SignInAttemptsUntil(lockoutEnd);
    }
}