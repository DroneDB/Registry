using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The tables of the jobs console on the MariaDB production runs: the rows the job hosts write, and what the storage view
/// says of the tables of the job storage and of the task history.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~JobsStorageMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Network)]
public class JobsStorageMariaDbTests : HangfireMySqlTestBase
{
    [Test]
    public async Task TheRowsOfTheHosts_AreWrittenOverAndForgottenAfterADay()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("jobhosts");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using (var scope = services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RegistryContext>().Database.MigrateAsync();
        var time = new FakeTime(new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
        var table = new JobHostHeartbeats(services.GetRequiredService<IServiceScopeFactory>(), time);

        JobHostHeartbeat Row(string machine, string version) => new()
        {
            Machine = machine, Role = "Default", Version = version, DisksJson = "[]", Cores = 4, CpuPercent = 12.5,
            MemoryUsedBytes = 5_000_000_000, StartedAtUtc = time.Now, UpdatedAtUtc = time.Now
        };

        await table.WriteAsync(Row("box", "1"));
        // Two processes of one machine, at once
        await Task.WhenAll(table.WriteAsync(Row("box", "2")), table.WriteAsync(Row("box", "2")));
        await Task.WhenAll(table.WriteAsync(Row("new", "1")), table.WriteAsync(Row("new", "1")));

        var rows = await table.ListAsync();
        rows.Select(h => (h.Machine, h.Version)).ShouldBe([("box", "2"), ("new", "1")]);
        (rows[0].CpuPercent, rows[0].MemoryUsedBytes, rows[0].UpdatedAtUtc).ShouldBe((12.5, 5_000_000_000, time.Now));

        time.Advance(JobHostHeartbeats.Kept + TimeSpan.FromMinutes(1));
        await table.WriteAsync(Row("new", "1"));
        await table.RemoveAsync("new");
        using var read = services.CreateScope();
        (await read.ServiceProvider.GetRequiredService<RegistryContext>().JobHostHeartbeats.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task TheStorage_HasTheTablesOfBothDatabases_WithTheIdsLeft()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("jobstorage");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        var storage = Storage();
        new BackgroundJobClient(storage, new JobFilterCollection()).Create(() => MonitoredJobs.Say(null),
            new EnqueuedState("builds"));
        Task Sql(string sql) => MariaDbServer.ExecuteAsync(Connection, sql);
        await Sql($"ALTER TABLE `{TablesPrefix}Set` MODIFY Id BIGINT NOT NULL AUTO_INCREMENT, AUTO_INCREMENT = 5000000000");
        await Sql($"ALTER TABLE `{TablesPrefix}State` AUTO_INCREMENT = 1200000000");

        using var scope = services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        await context.Database.MigrateAsync();
        var monitor = new HangfireJobsMonitor(storage, Configuration(), TablesPrefix);
        var console = new JobsStorageService(storage, Configuration(), monitor,
            JobsSnapshotScenarios.Recurring(monitor), context,
            Microsoft.Extensions.Options.Options.Create(new JobScheduleOptions { JobIndexRetentionDays = 30 }),
            Microsoft.Extensions.Options.Options.Create(new JobsConsoleSettings())) { TablesPrefix = TablesPrefix };

        var answer = console.Get();

        answer.Available.ShouldBeTrue();
        var tables = answer.Tables.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        tables.Keys.ShouldAllBe(name => name.StartsWith(TablesPrefix) || name == "JobIndices");
        tables.Values.ShouldAllBe(t => t.DataBytes > 0);

        var sets = tables[$"{TablesPrefix}Set"];
        (sets.AutoIncrement, sets.MaxId, sets.Level).ShouldBe((5000000000UL, (ulong)long.MaxValue, null));
        var states = tables[$"{TablesPrefix}State"];
        (states.AutoIncrement, states.MaxId, states.Level).ShouldBe((1200000000UL, (ulong)int.MaxValue, "warning"));
        states.UsedFraction!.Value.ShouldBe(1200000000d / int.MaxValue);
        // A string key: no ids to run out of
        var tasks = tables["JobIndices"];
        (tasks.AutoIncrement, tasks.MaxId, tasks.UsedFraction, tasks.Level).ShouldBe((null, null, null, null));
        tasks.IndexBytes.ShouldBeGreaterThan(0);

        answer.StateCounts.Select(c => (c.State, c.Count)).ShouldBe([("Enqueued", 1L)]);
        (answer.Retention.HangfireDays, answer.Retention.TaskDays)
            .ShouldBe(((int)storage.JobExpirationTimeout.TotalDays, 30));
        answer.Cleanups.Count.ShouldBe(5);
    }
}
