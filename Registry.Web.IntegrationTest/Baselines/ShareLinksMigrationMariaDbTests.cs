using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Common;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The share links on MariaDB, the production database: the migration creates the table on a database that has datasets,
/// and the token compares binary there (the database collation ignores letter case).
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~ShareLinksMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class ShareLinksMigrationMariaDbTests
{
    private const string BeforeMigration = "20261225144537_AddJobHostHeartbeats";

    [Test]
    public async Task TheMigratedTable_KeepsTheLinksOfADataset()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("share_links");
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString).BuildServiceProvider();

        int datasetId;
        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.GetService<IMigrator>().MigrateAsync(BeforeMigration);
            var dataset = Seed.Dataset(context, Seed.Organization(context, "acme"), "survey");
            await context.SaveChangesAsync();
            datasetId = dataset.Id;
        }

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.SafeMigrateAsync();
            (await context.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            context.Database.HasPendingModelChanges().ShouldBeFalse();
        }

        await ShareLinkStorageChecks.RunAsync(host, datasetId);
    }
}
