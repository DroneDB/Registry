using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

/// <summary>
/// The metrics of the jobs console and the filters of the admin task list on the MariaDB production runs: the same table
/// as on SQLite (<see cref="JobMetricsScenarios"/>), whose date arithmetic and text search are other statements here.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~JobMetricsMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Network)]
public class JobMetricsMariaDbTests
{
    [Test]
    public async Task TheTasksOfTheTable_GiveTheSameFiguresAndTheSameFilteredRows()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("jobmetrics");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using (var scope = services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.MigrateAsync();
            await JobMetricsScenarios.SeedAsync(context);
        }

        using var metrics = JobMetricsScenarios.Service(
            metricsServices => metricsServices
                .AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString)
                .AddScoped<IJobIndexQuery, JobIndexQuery>(),
            new FakeTime(JobMetricsScenarios.Now));

        await JobMetricsScenarios.TheMetrics(metrics);
        using var read = services.CreateScope();
        await JobMetricsScenarios.TheFilters(new JobIndexQuery(read.ServiceProvider.GetRequiredService<RegistryContext>()));
    }
}
