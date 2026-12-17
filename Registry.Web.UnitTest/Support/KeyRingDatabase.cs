using System;
using System.IO;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Data;
using Registry.Web.Utilities;

namespace Registry.Web.Test.Support;

/// <summary>
/// A registry database of its own (SQLite, migrated as the web server migrates it) for the tests of the Data Protection key
/// ring: each <see cref="Process"/> is one host of a deployment (the web server, a processing node), with its own container
/// and Data Protection services, that reads and writes the key ring of this one database.
/// </summary>
public sealed class KeyRingDatabase : IDisposable
{
    private const string SqliteMigrationsAssembly = "Registry.Web.Data.SqliteMigrations";

    private readonly string _root;

    /// <summary>Creates the database and applies every migration of the registry database.</summary>
    public KeyRingDatabase()
    {
        _root = Path.Combine(Path.GetTempPath(), "keyring-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        ConnectionString = $"Data Source={Path.Combine(_root, "registry.db")};Pooling=False";
        using var context = NewContext();
        context.Database.Migrate();
    }

    /// <summary>The SQLite connection string of the database, for a host built by the code under test.</summary>
    public string ConnectionString { get; }

    /// <summary>A host of the deployment, with the Data Protection services the hosts register.</summary>
    /// <returns>The Data Protection provider of that host.</returns>
    public IDataProtectionProvider Process() =>
        new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Sqlite, ConnectionString)
            .AddSharedDataProtection()
            .BuildServiceProvider()
            .GetRequiredService<IDataProtectionProvider>();

    /// <summary>A context on the database, to read the key ring the hosts wrote.</summary>
    /// <returns>A new context; the caller disposes it.</returns>
    public RegistryContext NewContext()
    {
        var options = new DbContextOptionsBuilder<RegistryContext>();
        Configure(options);
        return new RegistryContext(options.Options);
    }

    private void Configure(DbContextOptionsBuilder options) =>
        options.UseSqlite(ConnectionString, o => o.MigrationsAssembly(SqliteMigrationsAssembly));

    /// <inheritdoc />
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
