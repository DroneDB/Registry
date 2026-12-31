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
/// The SQLite migration of the invitations and of the account log, run for real on a database that has organizations; it
/// also reverts. The MySQL migration is covered on MariaDB (<c>InvitationsMigrationMariaDbTests</c>,
/// Registry.Web.IntegrationTest).
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
public class InvitationsMigrationTests
{
    private const string BeforeMigration = "20261226161014_AddDatasetShareLinks";

    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("invitationsmigration-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task TheMigratedTables_KeepTheInvitationsAndTheLog()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "registry.db"), Pooling = false
        }.ToString();
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Sqlite, connectionString).BuildServiceProvider();

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.GetService<IMigrator>().MigrateAsync(BeforeMigration);
            Seed.Organization(context, "acme");
            await context.SaveChangesAsync();
        }

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.SafeMigrateAsync();
            (await context.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            context.Database.HasPendingModelChanges().ShouldBeFalse();
        }

        await InvitationStorageChecks.RunAsync(host, "acme");

        using var after = host.CreateScope();
        var registry = after.ServiceProvider.GetRequiredService<RegistryContext>();
        await registry.GetService<IMigrator>().MigrateAsync(BeforeMigration);
        (await registry.Database.SqlQuery<long>(
                $"SELECT COUNT(*) AS Value FROM sqlite_master WHERE name IN ('OrganizationInvitations', 'AccountActivities')")
            .SingleAsync()).ShouldBe(0);
        await registry.Database.MigrateAsync();
        (await registry.OrganizationInvitations.CountAsync()).ShouldBe(0);
    }
}
