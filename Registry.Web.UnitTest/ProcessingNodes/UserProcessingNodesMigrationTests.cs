using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The tables of the nodes users add and the node record of a task, on SQLite: what the migration adds (and nothing else),
/// the keys the rows rely on (a title once per organization, the version as a concurrency token, the cascade with the
/// organization) and that the migration can be undone. The MariaDB counterpart is
/// <c>UserProcessingNodesMigrationMariaDbTests</c> (Registry.Web.IntegrationTest).
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserProcessingNodesMigrationTests"
/// </summary>
[TestFixture]
[Category(TestCategories.Baseline)]
public class UserProcessingNodesMigrationTests
{
    private const string MigrationSuffix = "_AddUserProcessingNodes";
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("userprocessingnodes-").FullName;

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private ServiceProvider Services() =>
        HostDbContexts.Build<RegistryContext>(DbProvider.Sqlite, $"Data Source={Path.Combine(_root, "nodes.db")};Mode=ReadWriteCreate");

    private static RegistryContext Context(ServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<RegistryContext>();

    private static OrganizationProcessingNode Node(string id, string orgSlug, string title, string url = "https://node.example") => new()
    {
        NodeId = id, OrgSlug = orgSlug, Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title), Url = url,
        CreatedBy = "owner", UpdatedBy = "owner", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, Version = 1
    };

    private static async Task AddOrganizationAsync(RegistryContext context, string slug)
    {
        context.Organizations.Add(new Organization { Slug = slug, Name = slug, CreationDate = DateTime.UtcNow, OwnerId = "owner" });
        await context.SaveChangesAsync();
    }

    [Test]
    public async Task TheMigratedTables_HaveTheirKeysAndIndexes_AndTheModelHasNoPendingChange()
    {
        await using var services = Services();
        using var context = Context(services);

        await context.GetService<IMigrator>().MigrateAsync();

        (await DuplicateDatasetSlugs.IndexNamesAsync(context, "OrganizationProcessingNodes")).ShouldBe(
            ["IX_OrganizationProcessingNodes_OrgSlug_TitleKey"], ignoreOrder: true);
        context.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public async Task ATitleIsTakenOncePerOrganization_ButAUrlMayBeStoredTwice_AndTwoOrganizationsMayShareATitle()
    {
        await using var services = Services();
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();
        await AddOrganizationAsync(context, "studio");
        await AddOrganizationAsync(context, "farm");

        // Two Lightning accounts: the same URL under two titles
        context.OrganizationProcessingNodes.AddRange(
            Node("o_aaaaaaaaaaaaaaaa", "studio", "Lightning A", "https://spark1.webodm.net"),
            Node("o_bbbbbbbbbbbbbbbb", "studio", "Lightning B", "https://spark1.webodm.net"),
            Node("o_cccccccccccccccc", "farm", "Lightning A", "https://spark1.webodm.net"));
        await context.SaveChangesAsync();

        // The same title with another letter case and surrounding blanks has the same key
        await using var other = Context(services);
        other.OrganizationProcessingNodes.Add(Node("o_dddddddddddddddd", "studio", "  LIGHTNING a "));
        var ex = await Should.ThrowAsync<DbUpdateException>(async () => await other.SaveChangesAsync());
        UniqueKeyViolation.Is(ex).ShouldBeTrue();
    }

    [Test]
    public async Task TheVersion_IsAConcurrencyToken_AWriterThatReadAnOlderOneDoesNotOverwrite()
    {
        await using var services = Services();
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();
        await AddOrganizationAsync(context, "studio");
        context.OrganizationProcessingNodes.Add(Node("o_aaaaaaaaaaaaaaaa", "studio", "Box"));
        context.UserNodeCredentials.Add(new UserNodeCredential
        {
            UserId = "jane", ConfigNodeId = "lightning", ProtectedToken = "ciphertext", CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow, Version = 1
        });
        await context.SaveChangesAsync();

        await using var first = Context(services);
        await using var second = Context(services);
        var a = await first.OrganizationProcessingNodes.SingleAsync();
        var b = await second.OrganizationProcessingNodes.SingleAsync();
        a.Version = 2; a.Title = "First";
        await first.SaveChangesAsync();
        b.Version = 2; b.Title = "Second";
        await Should.ThrowAsync<DbUpdateConcurrencyException>(async () => await second.SaveChangesAsync());

        await using var firstCredential = Context(services);
        await using var secondCredential = Context(services);
        var c = await firstCredential.UserNodeCredentials.SingleAsync();
        var d = await secondCredential.UserNodeCredentials.SingleAsync();
        c.Version = 2;
        await firstCredential.SaveChangesAsync();
        d.Version = 2;
        await Should.ThrowAsync<DbUpdateConcurrencyException>(async () => await secondCredential.SaveChangesAsync());

        (await Context(services).OrganizationProcessingNodes.SingleAsync()).Title.ShouldBe("First");
    }

    [Test]
    public async Task DeletingTheOrganization_DeletesItsNodes_AndOnlyThose_AndTheTasksKeepTheirNodeRecord()
    {
        await using var services = Services();
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();
        await AddOrganizationAsync(context, "studio");
        await AddOrganizationAsync(context, "farm");
        context.OrganizationProcessingNodes.AddRange(Node("o_aaaaaaaaaaaaaaaa", "studio", "Box"), Node("o_bbbbbbbbbbbbbbbb", "farm", "Box"));
        context.JobIndices.Add(new JobIndex
        {
            JobId = "job-1", OrgSlug = "studio", DsSlug = "survey", CurrentState = "Succeeded", CreatedAtUtc = DateTime.UtcNow,
            NodeId = "o_aaaaaaaaaaaaaaaa", NodeSource = "org", NodeLabel = "Box", NodeHost = "node.example:8443"
        });
        await context.SaveChangesAsync();

        context.Organizations.Remove(await context.Organizations.SingleAsync(o => o.Slug == "studio"));
        await context.SaveChangesAsync();

        (await Context(services).OrganizationProcessingNodes.Select(n => n.NodeId).ToArrayAsync()).ShouldBe(["o_bbbbbbbbbbbbbbbb"]);
        var job = await Context(services).JobIndices.SingleAsync();
        job.ShouldSatisfyAllConditions(
            j => j.NodeId.ShouldBe("o_aaaaaaaaaaaaaaaa"), j => j.NodeSource.ShouldBe("org"),
            j => j.NodeLabel.ShouldBe("Box"), j => j.NodeHost.ShouldBe("node.example:8443"));
    }

    [Test]
    public async Task ARowOfAnOrganizationThatDoesNotExist_IsRefused()
    {
        await using var services = Services();
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();

        context.OrganizationProcessingNodes.Add(Node("o_aaaaaaaaaaaaaaaa", "nobody", "Box"));

        await Should.ThrowAsync<DbUpdateException>(async () => await context.SaveChangesAsync());
    }

    [Test]
    public async Task ATaskWithoutANodeRecord_StaysNull_AndTheColumnsTakeTheirLengths()
    {
        await using var services = Services();
        using var context = Context(services);
        await context.GetService<IMigrator>().MigrateAsync();
        context.JobIndices.Add(new JobIndex { JobId = "job-1", OrgSlug = "a", DsSlug = "b", CurrentState = "Created", CreatedAtUtc = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var job = await Context(services).JobIndices.SingleAsync();
        job.NodeId.ShouldBeNull();
        job.NodeSource.ShouldBeNull();
        job.NodeLabel.ShouldBeNull();
        job.NodeHost.ShouldBeNull();

        var jobIndex = context.Model.FindEntityType(typeof(JobIndex))!;
        jobIndex.FindProperty(nameof(JobIndex.NodeId))!.GetMaxLength().ShouldBe(64);
        jobIndex.FindProperty(nameof(JobIndex.NodeSource))!.GetMaxLength().ShouldBe(16);
        jobIndex.FindProperty(nameof(JobIndex.NodeLabel))!.GetMaxLength().ShouldBe(100);
        jobIndex.FindProperty(nameof(JobIndex.NodeHost))!.GetMaxLength().ShouldBe(260);
    }

    [Test]
    public void TheFacetsOfTheTwoEntities_AreThoseOfTheContract()
    {
        using var services = Services();
        using var context = Context(services);

        var node = context.Model.FindEntityType(typeof(OrganizationProcessingNode))!;
        int Max(string property) => node.FindProperty(property)!.GetMaxLength()!.Value;
        Max(nameof(OrganizationProcessingNode.NodeId)).ShouldBe(24);
        Max(nameof(OrganizationProcessingNode.OrgSlug)).ShouldBe(128);
        Max(nameof(OrganizationProcessingNode.Title)).ShouldBe(100);
        Max(nameof(OrganizationProcessingNode.TitleKey)).ShouldBe(100);
        Max(nameof(OrganizationProcessingNode.Url)).ShouldBe(400);
        Max(nameof(OrganizationProcessingNode.ProtectedToken)).ShouldBe(8192);
        Max(nameof(OrganizationProcessingNode.Provider)).ShouldBe(64);
        node.FindProperty(nameof(OrganizationProcessingNode.ProtectedToken))!.IsNullable.ShouldBeTrue();
        node.FindProperty(nameof(OrganizationProcessingNode.Provider))!.IsNullable.ShouldBeTrue();
        node.FindProperty(nameof(OrganizationProcessingNode.Version))!.IsConcurrencyToken.ShouldBeTrue();
        node.GetForeignKeys().Single().DeleteBehavior.ShouldBe(DeleteBehavior.Cascade);
        node.GetIndexes().Single().IsUnique.ShouldBeTrue();

        var credential = context.Model.FindEntityType(typeof(UserNodeCredential))!;
        credential.FindPrimaryKey()!.Properties.Select(p => p.Name).ShouldBe([nameof(UserNodeCredential.UserId), nameof(UserNodeCredential.ConfigNodeId)]);
        credential.FindProperty(nameof(UserNodeCredential.UserId))!.GetMaxLength().ShouldBe(128);
        credential.FindProperty(nameof(UserNodeCredential.ConfigNodeId))!.GetMaxLength().ShouldBe(64);
        credential.FindProperty(nameof(UserNodeCredential.ProtectedToken))!.GetMaxLength().ShouldBe(8192);
        credential.FindProperty(nameof(UserNodeCredential.ProtectedToken))!.IsNullable.ShouldBeFalse();
        credential.FindProperty(nameof(UserNodeCredential.Version))!.IsConcurrencyToken.ShouldBeTrue();
        credential.GetForeignKeys().ShouldBeEmpty("the user is a plain reference: the identity store is another database");
    }

    [Test]
    public void TheTitleKey_IsTheTitleTrimmedAndLowercased_InTheInvariantCulture()
    {
        OrganizationProcessingNode.TitleKeyOf("  Studio Box ").ShouldBe("studio box");
        OrganizationProcessingNode.TitleKeyOf("Box").ShouldBe(OrganizationProcessingNode.TitleKeyOf("bOX"));
        OrganizationProcessingNode.TitleKeyOf("Ärger").ShouldBe("ärger");

        // Whatever the culture of the server: Turkish would make "TITLE" "tıtle"
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            OrganizationProcessingNode.TitleKeyOf("TITLE").ShouldBe("title");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Test]
    public async Task Down_DropsTheTablesAndTheColumns_AndUpRunsAgain()
    {
        await using var services = Services();
        using var context = Context(services);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var before = context.Database.GetMigrations().TakeWhile(m => !m.EndsWith(MigrationSuffix, StringComparison.Ordinal)).Last();

        await migrator.MigrateAsync(before);
        (await DuplicateDatasetSlugs.IndexNamesAsync(context, "OrganizationProcessingNodes")).ShouldBeEmpty();

        await migrator.MigrateAsync();
        await AddOrganizationAsync(context, "studio");
        context.OrganizationProcessingNodes.Add(Node("o_aaaaaaaaaaaaaaaa", "studio", "Box"));
        await context.SaveChangesAsync();
    }

    // The generated Up() is only the two tables, the four task columns and what the tables need (an index; on MySQL the
    // collation of the slug column and the foreign key that follows it): anything else means a stale design-time model
    [TestCase(typeof(Registry.Web.Data.SqliteMigrations.RegistryContextFactory), DbProvider.Sqlite)]
    [TestCase(typeof(Registry.Web.Data.MySqlMigrations.RegistryContextFactory), DbProvider.Mysql)]
    public void TheUpOfTheMigration_AddsTheTwoTablesAndTheFourColumns_AndNothingElse(Type factoryType, DbProvider provider)
    {
        using var context = (DbContext)factoryType.GetMethod("CreateDbContext")!.Invoke(Activator.CreateInstance(factoryType), [Array.Empty<string>()])!;
        var migrations = context.GetService<IMigrationsAssembly>();
        var type = migrations.Migrations.Single(m => m.Key.EndsWith(MigrationSuffix, StringComparison.Ordinal)).Value;
        var migration = migrations.CreateMigration(type, context.Database.ProviderName!);

        var operations = migration.UpOperations;

        operations.OfType<AddColumnOperation>().Select(o => $"{o.Table}.{o.Name}").ShouldBe(
            ["JobIndices.NodeHost", "JobIndices.NodeId", "JobIndices.NodeLabel", "JobIndices.NodeSource"], ignoreOrder: true);
        operations.OfType<CreateTableOperation>().Select(o => o.Name).ShouldBe(
            ["OrganizationProcessingNodes", "UserNodeCredentials"], ignoreOrder: true);
        operations.OfType<CreateIndexOperation>().Select(o => o.Name).ShouldBe(["IX_OrganizationProcessingNodes_OrgSlug_TitleKey"]);

        var others = operations.Where(o => o is not (AddColumnOperation or CreateTableOperation or CreateIndexOperation))
            .Select(o => o.GetType().Name).ToArray();
        if (provider == DbProvider.Sqlite)
            others.ShouldBeEmpty();
        else
            others.Distinct().OrderBy(n => n).ShouldBe(["AddForeignKeyOperation", "SqlOperation"]);

        migration.DownOperations.OfType<DropTableOperation>().Select(o => o.Name).ShouldBe(
            ["OrganizationProcessingNodes", "UserNodeCredentials"], ignoreOrder: true);
        migration.DownOperations.OfType<DropColumnOperation>().Count().ShouldBe(4);
    }
}
