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
using Registry.Web.Data.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The tables of the nodes users add on MariaDB, on a database whose organization slugs compare with another collation than
/// the one a new utf8mb4 column gets on the server (a database made years before on an older server), and on a fresh one:
/// the slug column of the nodes takes the collation of the slugs, the foreign key to them is added and cascades, and the
/// title key compares binary, so the unique index agrees with the application on what is the same title.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~UserProcessingNodesMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class UserProcessingNodesMigrationMariaDbTests
{
    private const string MigrationSuffix = "_AddUserProcessingNodes";
    private const string ForeignKey = "FK_OrganizationProcessingNodes_Organizations_OrgSlug";

    private MariaDbServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await MariaDbServer.GetAsync();

    private static RegistryContext Context(ServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<RegistryContext>();

    private static string BeforeTheMigration(RegistryContext context) =>
        context.Database.GetMigrations().TakeWhile(m => !m.EndsWith(MigrationSuffix, StringComparison.Ordinal)).Last();

    private static OrganizationProcessingNode Node(string id, string orgSlug, string title) => new()
    {
        NodeId = id, OrgSlug = orgSlug, Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title),
        Url = "https://node.example", CreatedBy = "owner", UpdatedBy = "owner", CreatedAtUtc = DateTime.UtcNow,
        UpdatedAtUtc = DateTime.UtcNow, Version = 1
    };

    [Test]
    public async Task OnSlugsOfAnotherCollation_TheTableIsCreated_WithTheirCollation_AndItsForeignKey()
    {
        await using var database = await _server.CreateDatabaseAsync("usernodes_collation");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(BeforeTheMigration(context));
        await OlderSlugCollation.ApplyAsync(database);
        (await OlderSlugCollation.OfAsync(database, "Organizations", "Slug")).ShouldBe(OlderSlugCollation.Collation);

        await migrator.MigrateAsync();

        (await OlderSlugCollation.OfAsync(database, "OrganizationProcessingNodes", "OrgSlug")).ShouldBe(OlderSlugCollation.Collation);
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() " +
                $"AND CONSTRAINT_NAME = '{ForeignKey}' AND REFERENCED_TABLE_NAME = 'Organizations' AND DELETE_RULE = 'CASCADE'"))
            .ShouldBe(1L);
        context.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public async Task OnAFreshDatabase_TheSlugTakesTheCollationOfTheOrganizations_AndTheTitleKeyIsBinary()
    {
        await using var database = await _server.CreateDatabaseAsync("usernodes_fresh");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);

        await context.GetService<IMigrator>().MigrateAsync();

        (await OlderSlugCollation.OfAsync(database, "OrganizationProcessingNodes", "OrgSlug"))
            .ShouldBe(await OlderSlugCollation.OfAsync(database, "Organizations", "Slug"));
        (await OlderSlugCollation.OfAsync(database, "OrganizationProcessingNodes", "TitleKey")).ShouldBe("utf8mb4_bin");
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COLUMN_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() " +
                "AND TABLE_NAME = 'JobIndices' AND COLUMN_NAME = 'NodeHost'"))
            .ShouldBe("varchar(260)");
    }

    [Test]
    public async Task TheUniqueTitle_AgreesWithTheApplication_OnWhatIsTheSameTitle_AndTheOrganizationCascades()
    {
        await using var database = await _server.CreateDatabaseAsync("usernodes_unique");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();
        context.Organizations.AddRange(
            new Organization { Slug = "studio", Name = "Studio", CreationDate = DateTime.UtcNow, OwnerId = "owner" },
            new Organization { Slug = "farm", Name = "Farm", CreationDate = DateTime.UtcNow, OwnerId = "owner" });
        await context.SaveChangesAsync();

        // The application tells titles apart by their lowercase key: "Box" and "box" are one title
        context.OrganizationProcessingNodes.AddRange(
            Node("o_aaaaaaaaaaaaaaaa", "studio", "Box"), Node("o_bbbbbbbbbbbbbbbb", "studio", "Other box"),
            Node("o_cccccccccccccccc", "farm", "Box"));
        await context.SaveChangesAsync();

        await using var duplicate = Context(services);
        duplicate.OrganizationProcessingNodes.Add(Node("o_dddddddddddddddd", "studio", " BOX "));
        var ex = await Should.ThrowAsync<DbUpdateException>(async () => await duplicate.SaveChangesAsync());
        UniqueKeyViolation.Is(ex).ShouldBeTrue();

        // The index compares the key as the application made it: keys that differ in letter case only (written by something
        // that did not lowercase them) are two rows, where a case-insensitive column would call them one
        await MariaDbServer.ExecuteAsync(database.ConnectionString,
            "INSERT INTO OrganizationProcessingNodes (NodeId, OrgSlug, Title, TitleKey, Url, CreatedBy, CreatedAtUtc, UpdatedBy, UpdatedAtUtc, Version) " +
            "VALUES ('o_eeeeeeeeeeeeeeee', 'studio', 'BOX', 'BOX', 'https://node.example', 'x', NOW(6), 'x', NOW(6), 1);");

        // Deleting the organization deletes its nodes
        context.Organizations.Remove(await context.Organizations.SingleAsync(o => o.Slug == "studio"));
        await context.SaveChangesAsync();
        (await Context(services).OrganizationProcessingNodes.Select(n => n.NodeId).ToArrayAsync()).ShouldBe(["o_cccccccccccccccc"]);
    }

    [Test]
    public async Task Down_DropsTheTables_AndUpRunsAgain_OnSlugsOfAnotherCollation()
    {
        await using var database = await _server.CreateDatabaseAsync("usernodes_down");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        var migrator = context.GetService<IMigrator>();
        var before = BeforeTheMigration(context);
        await migrator.MigrateAsync(before);
        await OlderSlugCollation.ApplyAsync(database);
        await migrator.MigrateAsync();

        await migrator.MigrateAsync(before);
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() " +
                "AND TABLE_NAME IN ('OrganizationProcessingNodes', 'UserNodeCredentials')"))
            .ShouldBe(0L);
        (await MariaDbServer.ScalarAsync(database.ConnectionString,
                "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() " +
                "AND TABLE_NAME = 'JobIndices' AND COLUMN_NAME LIKE 'Node%'"))
            .ShouldBe(0L);

        await migrator.MigrateAsync();
        (await OlderSlugCollation.OfAsync(database, "OrganizationProcessingNodes", "OrgSlug")).ShouldBe(OlderSlugCollation.Collation);
    }
}
