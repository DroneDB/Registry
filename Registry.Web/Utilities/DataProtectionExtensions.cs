using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Data;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities;

/// <summary>
/// Wires up ASP.NET Core Data Protection with the key ring that every host of a deployment shares, so the web server and
/// the processing nodes encrypt and decrypt the same payloads: the tokens of the processing nodes users store, the
/// credentials of a queued remote import, and the account tokens of Identity (password reset, e-mail confirmation).
/// </summary>
public static class DataProtectionExtensions
{
    private const string ApplicationName = "DroneDB-Registry";

    /// <summary>
    /// Registers Data Protection with its keys in the registry database (<see cref="RegistryContext.DataProtectionKeys"/>).
    /// The keys protect data kept for months in that database, so they live and are backed up with it, never in the
    /// cache (Redis may be emptied at any restart) or in the folder of one process. Every host already reaches the
    /// registry database, so no setting is needed. Requires <see cref="RegistryContext"/> to be
    /// registered; the web server creates the table with its migrations before the nodes start.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddSharedDataProtection(this IServiceCollection services)
    {
        services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToDbContext<RegistryContext>();

        return services;
    }

    /// <summary>
    /// The plaintext of a stored secret. One that cannot be decrypted (its key is gone: the key ring was lost, the row comes
    /// from another database) is no fault of the server that a retry would pass: it is refused with
    /// <paramref name="unreadable"/>, the sentence that tells the user what to enter again.
    /// </summary>
    /// <param name="protector">The protector of the purpose the secret was stored with.</param>
    /// <param name="ciphertext">The stored secret.</param>
    /// <param name="unreadable">What the user reads when it cannot be decrypted.</param>
    /// <exception cref="BadRequestException">The secret cannot be decrypted.</exception>
    public static string UnprotectStored(this IDataProtector protector, string ciphertext, string unreadable)
    {
        try
        {
            return protector.Unprotect(ciphertext);
        }
        catch (CryptographicException ex)
        {
            throw new BadRequestException(unreadable, noRetry: true, ex);
        }
    }
}
