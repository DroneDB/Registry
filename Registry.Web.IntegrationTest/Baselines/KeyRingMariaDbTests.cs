using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The Data Protection key ring on MariaDB, the production database: the migration creates its table, the web server and a
/// processing node (two containers, one database) decrypt each other's node tokens, and the keys are rows of the registry
/// database that a restart of every host keeps.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~KeyRingMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class KeyRingMariaDbTests
{
    private const string Token = "9f1c6b7e-lightning-token-0123456789";

    private MariaDbServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await MariaDbServer.GetAsync();

    private static ServiceProvider Host(string connectionString) =>
        new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, connectionString)
            .AddSharedDataProtection()
            .BuildServiceProvider();

    private static NodeCredentialProtector Protector(ServiceProvider host) =>
        new(host.GetRequiredService<IDataProtectionProvider>());

    [Test]
    public async Task TheWebServerAndANode_ShareTheKeyRing_InTheRegistryDatabase_AcrossRestarts()
    {
        await using var database = await _server.CreateDatabaseAsync("keyring_shared");
        await using (var migrating = Host(database.ConnectionString))
        {
            using var scope = migrating.CreateScope();
            await scope.ServiceProvider.GetRequiredService<RegistryContext>().GetService<IMigrator>().MigrateAsync();
        }

        string ciphertext;
        await using (var webServer = Host(database.ConnectionString))
        await using (var node = Host(database.ConnectionString))
        {
            ciphertext = Protector(webServer).Protect(Token);
            Protector(node).Unprotect(ciphertext).ShouldBe(Token);
            Protector(webServer).Unprotect(Protector(node).Protect(Token)).ShouldBe(Token);
        }

        // Every host restarted: only the database is left
        await using var restarted = Host(database.ConnectionString);
        Protector(restarted).Unprotect(ciphertext).ShouldBe(Token);
        using var check = restarted.CreateScope();
        var keys = await check.ServiceProvider.GetRequiredService<RegistryContext>().DataProtectionKeys.ToListAsync();
        keys.ShouldHaveSingleItem().Xml.ShouldNotBeNull().ShouldContain("<key ");
    }
}
