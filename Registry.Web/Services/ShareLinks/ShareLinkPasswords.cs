using Microsoft.AspNetCore.Identity;
using Registry.Web.Identity.Models;

namespace Registry.Web.Services.ShareLinks;

/// <summary>
/// The hashes of the passwords of the share links, made by the password hasher of the user accounts: one reviewed method.
/// </summary>
public sealed class ShareLinkPasswords(IPasswordHasher<User> hasher)
{
    // The hasher of Identity takes the user the password is of and does not read it: a link has none
    private static readonly User NoUser = new();

    /// <summary>The hash to store for <paramref name="password"/>.</summary>
    public string Hash(string password) => hasher.HashPassword(NoUser, password);

    /// <summary>Whether <paramref name="password"/> is the one <paramref name="hash"/> was made of.</summary>
    public bool Matches(string hash, string password) =>
        hasher.VerifyHashedPassword(NoUser, hash, password) != PasswordVerificationResult.Failed;
}
