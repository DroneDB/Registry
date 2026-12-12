using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Data;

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
}
