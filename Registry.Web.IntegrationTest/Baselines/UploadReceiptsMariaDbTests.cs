using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// The receipts of uploads on MariaDB, the production database: the migration creates the table, requests with one upload
/// id at the same moment let one of them hold it (the key refuses the second insert), an id that differs in letter case
/// only is another upload (binary collation), and the receipt is read by a host that started again.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~UploadReceiptsMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class UploadReceiptsMariaDbTests
{
    private static readonly UploadReceiptKey Key = new("org", "ds", "upload-0001-abcd");

    private MariaDbServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await MariaDbServer.GetAsync();

    private static DatabaseUploadReceiptStore Store(ServiceProvider host) =>
        new(host.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new UploadSettings()));

    [Test]
    public async Task OneRequestHoldsAnId_TheCaseOfAnIdCounts_AndTheReceiptOutlivesTheHost()
    {
        await using var database = await _server.CreateDatabaseAsync("upload_receipts");
        await using var host = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString).BuildServiceProvider();
        using (var scope = host.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RegistryContext>().GetService<IMigrator>().MigrateAsync();
        var store = Store(host);

        var claims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.ClaimAsync(Key))));
        claims.Count(c => c == null).ShouldBe(1);

        (await store.ClaimAsync(Key with { UploadId = "UPLOAD-0001-ABCD" })).ShouldBeNull();

        await store.SetAsync(Key, UploadReceiptState.Done, []);
        await using var restarted = new ServiceCollection()
            .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString).BuildServiceProvider();
        (await Store(restarted).GetAsync(Key)).ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Done);
        using var check = restarted.CreateScope();
        (await check.ServiceProvider.GetRequiredService<RegistryContext>().UploadReceipts.CountAsync()).ShouldBe(2);
    }
}
