using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The report settings table on a database whose organization slugs compare with another collation than the one a new
/// utf8mb4 column gets on the server: a database made years before on an older server (production was made on MariaDB 10,
/// with <c>utf8mb4_general_ci</c> slugs, and runs MariaDB 13, which gives new columns <c>utf8mb4_uca1400_ai_ci</c>). The
/// foreign key of the new table needs the same collation on both sides, or the server refuses the table and the host stops
/// at start-up. The test gives the slug columns <c>utf8mb4_unicode_ci</c>, which no server gives a new column by default.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~ReportSettingsMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class ReportSettingsMigrationMariaDbTests
{
    private const string OlderCollation = "utf8mb4_unicode_ci";

    private MariaDbServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await MariaDbServer.GetAsync();

    private static RegistryContext Context(ServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<RegistryContext>();

    [Test]
    public async Task OnSlugsOfAnotherCollation_TheTableIsCreated_WithTheirCollation_AndItsForeignKey()
    {
        await using var database = await _server.CreateDatabaseAsync("reportsettings_collation");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        var migrator = context.GetService<IMigrator>();

        var beforeReportSettings = context.Database.GetMigrations()
            .TakeWhile(m => !m.EndsWith("_AddOrganizationReportSettings", StringComparison.Ordinal)).Last();
        await migrator.MigrateAsync(beforeReportSettings);
        await GiveTheSlugsAnOlderCollationAsync(database);
        (await SlugCollationAsync(database, "Organizations", "Slug")).ShouldBe(OlderCollation);

        await migrator.MigrateAsync();

        (await SlugCollationAsync(database, "OrganizationReportSettings", "OrganizationSlug")).ShouldBe(OlderCollation);
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() " +
                "AND CONSTRAINT_NAME = 'FK_OrganizationReportSettings_Organizations_OrganizationSlug' " +
                "AND REFERENCED_TABLE_NAME = 'Organizations' AND DELETE_RULE = 'CASCADE'"))
            .ShouldBe(1L);
        context.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public async Task OnAFreshDatabase_TheKeyTakesTheCollationOfTheSlugs()
    {
        await using var database = await _server.CreateDatabaseAsync("reportsettings_fresh");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);

        await context.GetService<IMigrator>().MigrateAsync();

        (await SlugCollationAsync(database, "OrganizationReportSettings", "OrganizationSlug"))
            .ShouldBe(await SlugCollationAsync(database, "Organizations", "Slug"));
    }

    [Test]
    public async Task Down_DropsTheTable_AndUpRunsAgain_OnSlugsOfAnotherCollation()
    {
        await using var database = await _server.CreateDatabaseAsync("reportsettings_down");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        var migrator = context.GetService<IMigrator>();
        var beforeReportSettings = context.Database.GetMigrations()
            .TakeWhile(m => !m.EndsWith("_AddOrganizationReportSettings", StringComparison.Ordinal)).Last();
        await migrator.MigrateAsync(beforeReportSettings);
        await GiveTheSlugsAnOlderCollationAsync(database);
        await migrator.MigrateAsync();

        await migrator.MigrateAsync(beforeReportSettings);
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'OrganizationReportSettings'"))
            .ShouldBe(0L);

        await migrator.MigrateAsync();
        (await SlugCollationAsync(database, "OrganizationReportSettings", "OrganizationSlug")).ShouldBe(OlderCollation);
    }

    /// <summary>
    /// <c>Organizations.Slug</c> and every column with a foreign key to it get <see cref="OlderCollation"/>, as the columns
    /// of a database made on an older server have the default of that server. The server changes no column a foreign key
    /// uses, so the keys go first and come back the same (name, columns, delete rule) after the change.
    /// </summary>
    private static async Task GiveTheSlugsAnOlderCollationAsync(MariaDbServer.TestDatabase database)
    {
        const string definition = "varchar(128) CHARACTER SET utf8mb4 COLLATE " + OlderCollation + " NOT NULL";
        var keys = await MariaDbServer.ScalarAsync(database.ConnectionString,
            "SELECT GROUP_CONCAT(CONCAT_WS('|', k.CONSTRAINT_NAME, k.TABLE_NAME, k.COLUMN_NAME, r.DELETE_RULE) SEPARATOR ',') " +
            "FROM information_schema.KEY_COLUMN_USAGE k JOIN information_schema.REFERENTIAL_CONSTRAINTS r " +
            "ON r.CONSTRAINT_SCHEMA = k.TABLE_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME " +
            "WHERE k.TABLE_SCHEMA = DATABASE() AND k.REFERENCED_TABLE_NAME = 'Organizations' AND k.REFERENCED_COLUMN_NAME = 'Slug'") as string;
        keys.ShouldNotBeNullOrEmpty();
        var foreignKeys = keys.Split(',').Select(k => k.Split('|')).ToArray();

        var statements = foreignKeys.Select(k => $"ALTER TABLE `{k[1]}` DROP FOREIGN KEY `{k[0]}`;")
            .Append($"ALTER TABLE `Organizations` MODIFY `Slug` {definition};")
            .Concat(foreignKeys.Select(k => $"ALTER TABLE `{k[1]}` MODIFY `{k[2]}` {definition};"))
            .Concat(foreignKeys.Select(k =>
                $"ALTER TABLE `{k[1]}` ADD CONSTRAINT `{k[0]}` FOREIGN KEY (`{k[2]}`) REFERENCES `Organizations` (`Slug`) ON DELETE {k[3]};"));
        await MariaDbServer.ExecuteAsync(database.ConnectionString, string.Join(Environment.NewLine, statements));
    }

    private static async Task<string?> SlugCollationAsync(MariaDbServer.TestDatabase database, string table, string column) =>
        await MariaDbServer.ScalarAsync(database.ConnectionString,
            $"SELECT COLLATION_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME = '{column}'") as string;
}
