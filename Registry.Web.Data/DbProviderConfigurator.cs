using System;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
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
            DbProvider.Sqlite => options.UseSqlite(connectionString, x => x.MigrationsAssembly(migrationsAssembly))
                .AddInterceptors(SqliteConnectionSettings.Instance),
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

        // A query or a save whose caller went away is canceled, whatever the connection throws when it ends
        options.ReplaceService<IExceptionDetector, CallerCanceledExceptionDetector>();
#if DEBUG
        options.EnableSensitiveDataLogging();
#endif
        return options;
    }

    /// <summary>
    /// What EF Core logs as a canceled query or save (Debug) instead of a failed one (Error, with the stack): an
    /// <see cref="OperationCanceledException"/>, and any failure once the token of the operation is canceled. A request
    /// that ends while its query runs (the client went away) leaves the query to fail with whatever the connection throws
    /// then (an <c>IOException</c> of the MySQL socket), not with a cancellation; a failure while the token is not
    /// canceled is still an error.
    /// </summary>
    private sealed class CallerCanceledExceptionDetector : IExceptionDetector
    {
        public bool IsCancellation(Exception exception, CancellationToken cancellationToken = default) =>
            exception is OperationCanceledException || cancellationToken.IsCancellationRequested;
    }

    private static string ProviderName(DbProvider provider) => provider switch
    {
        DbProvider.Sqlite => "Sqlite",
        DbProvider.Mysql => "MySql",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), $"Unrecognised provider: '{provider}'")
    };
}
