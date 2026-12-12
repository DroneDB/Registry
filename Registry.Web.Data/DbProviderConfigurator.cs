using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Registry.Web.Data;

/// <summary>
/// The one place that turns a <see cref="DbProvider"/>, a connection string and a migrations assembly into the
/// provider configuration of a DbContext: the host (<c>AddDbContextWithProvider</c>) and the design-time factories of the
/// four migrations projects (<see cref="DesignTimeContexts"/>) call it, so <c>dotnet ef</c> and the running host
/// configure SQLite and MySQL/MariaDB the same way.
/// </summary>
public static class DbProviderConfigurator
{
    /// <summary>
    /// The name of the migrations assembly of one database on one provider: <c>Registry.Web.{Data|Identity}.{Sqlite|MySql}Migrations</c>.
    /// </summary>
    /// <param name="database">The database: <c>Data</c> (registry) or <c>Identity</c>.</param>
    public static string MigrationsAssemblyName(string database, DbProvider provider) =>
        $"Registry.Web.{database}.{ProviderName(provider)}Migrations";

    /// <summary>
    /// Configures <paramref name="options"/> for <paramref name="provider"/>. MySQL and MariaDB retry on transient failure
    /// and need the server version: <paramref name="mySqlVersion"/> is asked for it (with the connection string) only
    /// when the provider is MySQL, so a host resolves the version lazily and a design-time run pins it.
    /// </summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, DbProvider provider,
        string connectionString, string migrationsAssembly, Func<string, ServerVersion> mySqlVersion)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mySqlVersion);

        _ = provider switch
        {
            DbProvider.Sqlite => options.UseSqlite(connectionString, x => x.MigrationsAssembly(migrationsAssembly)),
            DbProvider.Mysql => options.UseMySql(connectionString, mySqlVersion(connectionString), x =>
            {
                x.EnableRetryOnFailure();
                x.MigrationsAssembly(migrationsAssembly);
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), $"Unrecognised provider: '{provider}'")
        };

        // Not in the contexts' OnConfiguring: a context that changes its options there cannot be pooled
        options.EnableDetailedErrors();

        // A command the database refused ends in an exception that EF Core logs again with the exception when it ends a
        // save or a query, and that the code answers (a lost race for a unique slug is a 400): the line of the command
        // alone, which carries no exception and so cannot be told apart, is no error of the server
        options.ConfigureWarnings(warnings => warnings.Log((RelationalEventId.CommandError, LogLevel.Debug)));
#if DEBUG
        options.EnableSensitiveDataLogging();
#endif
        return options;
    }

    private static string ProviderName(DbProvider provider) => provider switch
    {
        DbProvider.Sqlite => "Sqlite",
        DbProvider.Mysql => "MySql",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), $"Unrecognised provider: '{provider}'")
    };
}
