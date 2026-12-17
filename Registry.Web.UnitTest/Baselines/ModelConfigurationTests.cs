using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The model is configured by one <see cref="IEntityTypeConfiguration{TEntity}"/> per entity (a new entity is a new
/// class, never an edit of the context), and the EF tools build each context from the migrations project that carries
/// its <see cref="IDesignTimeDbContextFactory{TContext}"/>, with the provider and migrations assembly of that project.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ModelConfigurationTests"
/// </summary>
[TestFixture]
[Category(TestCategories.Baseline)]
public class ModelConfigurationTests
{
    private static IEnumerable<Type> ConfigurationTypes(Type context) => context.Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetInterfaces().Any(i =>
            i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>)));

    private static IEnumerable<Type> ConfiguredEntities(Type context) => ConfigurationTypes(context)
        .SelectMany(t => t.GetInterfaces())
        .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEntityTypeConfiguration<>))
        .Select(i => i.GetGenericArguments()[0]);

    [Test]
    public void EveryEntityOfTheRegistryModel_HasOneConfigurationClass()
    {
        using var context = TestDb.CreateContext<RegistryContext>(_ => { });

        var entities = context.Model.GetEntityTypes().Select(e => e.ClrType).ToList();
        var configured = ConfiguredEntities(typeof(RegistryContext)).ToList();

        configured.ShouldBe(entities, ignoreOrder: true,
            "each entity of the model is configured by exactly one IEntityTypeConfiguration class");
    }

    [Test]
    public void TheUserOfTheIdentityModel_HasItsConfigurationClass()
    {
        // The Identity entities (roles, claims, logins, tokens) are the framework's; the application's own entity is User
        ConfiguredEntities(typeof(ApplicationDbContext)).ShouldBe([typeof(User)]);
    }

    private static IEnumerable<TestCaseData> Factories()
    {
        yield return new TestCaseData(typeof(Registry.Web.Data.SqliteMigrations.RegistryContextFactory), DbProvider.Sqlite)
            .SetName("Registry, Sqlite");
        yield return new TestCaseData(typeof(Registry.Web.Data.MySqlMigrations.RegistryContextFactory), DbProvider.Mysql)
            .SetName("Registry, MySql");
        yield return new TestCaseData(typeof(Registry.Web.Identity.SqliteMigrations.ApplicationDbContextFactory), DbProvider.Sqlite)
            .SetName("Identity, Sqlite");
        yield return new TestCaseData(typeof(Registry.Web.Identity.MySqlMigrations.ApplicationDbContextFactory), DbProvider.Mysql)
            .SetName("Identity, MySql");
    }

    // The context the EF tools build with the design-time factory of a migrations project
    private static DbContext CreateDesignTimeContext(Type factoryType)
    {
        var instance = Activator.CreateInstance(factoryType)!;
        var create = factoryType.GetMethod(nameof(IDesignTimeDbContextFactory<DbContext>.CreateDbContext))!;
        return (DbContext)create.Invoke(instance, [Array.Empty<string>()])!;
    }

    [TestCaseSource(nameof(Factories))]
    public void TheDesignTimeFactory_BuildsItsContext_OnItsProvider_WithItsMigrationsAssembly(Type factoryType,
        DbProvider provider)
    {
        var contextType = factoryType.GetInterfaces().Single(i => i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>))
            .GetGenericArguments()[0];

        using var context = CreateDesignTimeContext(factoryType);

        context.GetType().ShouldBe(contextType);
        var database = contextType == typeof(RegistryContext) ? "Data" : "Identity";
        var migrations = context.GetService<IMigrationsAssembly>();
        migrations.Assembly.GetName().Name.ShouldBe(DbProviderConfigurator.MigrationsAssemblyName(database, provider));
        migrations.Assembly.ShouldBe(factoryType.Assembly, "the factory is in the migrations project it builds for");
        migrations.ModelSnapshot.ShouldNotBeNull();
        (provider == DbProvider.Sqlite ? context.Database.IsSqlite() : context.Database.IsMySql()).ShouldBeTrue();
        context.Database.HasPendingModelChanges().ShouldBeFalse(
            "the contexts of the tools are the contexts the host builds: same model, same snapshot");
    }

    [Test]
    public void TheDesignTimeConnection_IsTheEnvironmentVariable_ElseAThrowAwayLocalDatabase()
    {
        var factory = new Registry.Web.Data.SqliteMigrations.RegistryContextFactory();
        var saved = Environment.GetEnvironmentVariable(DesignTimeContexts.ConnectionEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(DesignTimeContexts.ConnectionEnvironmentVariable, null);
            using (var context = factory.CreateDbContext([]))
                context.Database.GetConnectionString()!.ShouldContain("registry-design-time.db");

            Environment.SetEnvironmentVariable(DesignTimeContexts.ConnectionEnvironmentVariable,
                "Data Source=from-the-environment.db");
            using (var context = factory.CreateDbContext([]))
                context.Database.GetConnectionString().ShouldBe("Data Source=from-the-environment.db");
        }
        finally
        {
            Environment.SetEnvironmentVariable(DesignTimeContexts.ConnectionEnvironmentVariable, saved);
        }
    }

    [Test]
    public void TheMySqlServerVersion_OfADesignTimeRun_IsPinned_NeverProbed()
    {
        var factory = new Registry.Web.Data.MySqlMigrations.RegistryContextFactory();
        var saved = Environment.GetEnvironmentVariable(DesignTimeContexts.MySqlVersionEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(DesignTimeContexts.MySqlVersionEnvironmentVariable, "8.0.36-mysql");
            using var context = factory.CreateDbContext([]);

            // Nothing is listening on the fallback connection: building the context and its model must not connect
            context.Model.GetEntityTypes().ShouldNotBeEmpty();
            context.GetService<IMigrationsAssembly>().Migrations.ShouldNotBeEmpty();
        }
        finally
        {
            Environment.SetEnvironmentVariable(DesignTimeContexts.MySqlVersionEnvironmentVariable, saved);
        }
    }

    // Every SQLite connection of a context waits in SQLite for a writer that holds the database (its default timeout), and
    // in WAL mode commits without flushing the disk at each commit; another journal mode keeps the safe default (FULL)
    [TestCase("wal", 1)]
    [TestCase("delete", 2)]
    public void ASqliteConnection_WaitsForTheWriter_AndInWalMode_FlushesAtCheckpoints(string journalMode, long synchronous)
    {
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"registry-pragmas-{Guid.NewGuid():N}.sqlite");
        var connectionString = $"Data Source={file};Pooling=False;Default Timeout=7";
        try
        {
            using (var init = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
            {
                init.Open();
                using var mode = init.CreateCommand();
                mode.CommandText = $"PRAGMA journal_mode={journalMode};";
                mode.ExecuteNonQuery();
            }

            var options = new DbContextOptionsBuilder<RegistryContext>();
            DbProviderConfigurator.Configure(options, DbProvider.Sqlite, connectionString,
                DbProviderConfigurator.MigrationsAssemblyName("Data", DbProvider.Sqlite),
                _ => throw new InvalidOperationException("SQLite has no server version"));
            using var context = new RegistryContext(options.Options);

            context.Database.OpenConnection();
            using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA busy_timeout;";
            Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(7000);
            command.CommandText = "PRAGMA synchronous;";
            Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(synchronous);
            context.Database.CloseConnection();
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                System.IO.File.Delete(file + suffix);
        }
    }

    // EF Core writes the SQL of migrationBuilder.Sql into a generated script (dotnet ef migrations script) as given, with
    // no terminator of its own: a statement without its ';' runs into the next one, a syntax error for a DBA who applies
    // the script with the mysql or sqlite3 client
    [TestCaseSource(nameof(Factories))]
    public void EveryRawSqlStatementOfAMigration_EndsWithASemicolon(Type factoryType, DbProvider _)
    {
        using var context = CreateDesignTimeContext(factoryType);
        var migrations = context.GetService<IMigrationsAssembly>();
        var activeProvider = context.Database.ProviderName.ShouldNotBeNull();

        var unterminated = migrations.Migrations.Values
            .Select(type => migrations.CreateMigration(type, activeProvider))
            .SelectMany(m => m.UpOperations.Concat(m.DownOperations).OfType<SqlOperation>()
                .Where(op => !op.Sql.TrimEnd().EndsWith(';'))
                .Select(op => $"{m.GetType().Name}: {op.Sql.Trim()}"))
            .ToList();

        unterminated.ShouldBeEmpty();
    }
}
