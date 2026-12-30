using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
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
/// The SQLite migration of the share links, run for real on a database that has datasets; it also reverts. The MySQL
/// migration is covered on MariaDB (<c>ShareLinksMigrationMariaDbTests</c>, Registry.Web.IntegrationTest).
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
public class ShareLinksMigrationTests
{
    private const string BeforeMigration = "20261225144533_AddJobHostHeartbeats";

    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("sharelinksmigration-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task TheMigratedTable_KeepsTheLinksOfADataset()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "registry.db"), Pooling = false
        }.ToString();
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Sqlite, connectionString).BuildServiceProvider();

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

        using var after = host.CreateScope();
        var registry = after.ServiceProvider.GetRequiredService<RegistryContext>();
        await registry.GetService<IMigrator>().MigrateAsync(BeforeMigration);
        (await registry.Database.SqlQuery<long>(
                $"SELECT COUNT(*) AS Value FROM sqlite_master WHERE name = 'DatasetShareLinks'").SingleAsync())
            .ShouldBe(0);
        await registry.Database.MigrateAsync();
        (await registry.DatasetShareLinks.CountAsync()).ShouldBe(0);
    }
}
