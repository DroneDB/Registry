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
/// The invitations and the account log on MariaDB, the production database: the migration runs on a database that has
/// organizations whose slugs compare with another collation than a new column gets (production was made on an older
/// server), and the hash of a token compares binary there.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~InvitationsMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class InvitationsMigrationMariaDbTests
{
    [Test]
    public async Task OnSlugsOfAnotherCollation_TheMigratedTables_KeepTheInvitationsAndTheLog()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("invitations");
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString).BuildServiceProvider();

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            var before = context.Database.GetMigrations()
                .TakeWhile(m => !m.EndsWith("_AddInvitationsAndActivity", StringComparison.Ordinal)).Last();
            await context.GetService<IMigrator>().MigrateAsync(before);
            Seed.Organization(context, "acme");
            await context.SaveChangesAsync();
        }

        await OlderSlugCollation.ApplyAsync(database);

        using (var scope = host.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.SafeMigrateAsync();
            (await context.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            context.Database.HasPendingModelChanges().ShouldBeFalse();
        }

        (await OlderSlugCollation.OfAsync(database, "OrganizationInvitations", "OrganizationSlug"))
            .ShouldBe(OlderSlugCollation.Collation);
        await InvitationStorageChecks.RunAsync(host, "acme");
    }
}
