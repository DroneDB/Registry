using System;
using System.Linq;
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
/// The brands and the given-up subdomains on MariaDB, the production database.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~BrandsMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class BrandsMigrationMariaDbTests
{
    [Test]
    public async Task TheMigratedTables_KeepOneBrandForEachOwnerAndName()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("brands");
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString).BuildServiceProvider();

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            var before = context.Database.GetMigrations()
                .TakeWhile(m => !m.EndsWith("_AddBrandsAndSites", StringComparison.Ordinal)).Last();
            await context.GetService<IMigrator>().MigrateAsync(before);
        }

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.SafeMigrateAsync();
            (await context.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            context.Database.HasPendingModelChanges().ShouldBeFalse();
        }

        await BrandStorageChecks.RunAsync(host);
    }
}
