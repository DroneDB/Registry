using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.MySql;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// One live picture of the jobs on the MariaDB production runs, over a history of 50,000 tasks: what it counts, how many
/// statements it takes, how long it takes, and that none of them reads the whole task history.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~JobsSnapshotMariaDbTests" --logger "console;verbosity=detailed"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Network)]
public class JobsSnapshotMariaDbTests : HangfireMySqlTestBase
{
    private const int History = 50_000;
    private const int Workers = 13;
    private const int Waiting = 300;

    // A state a worker would set, so that jobs run with no server of this process reading the storage meanwhile
    private sealed class Running(string serverId, DateTime startedAt) : IState
    {
        public string Name => ProcessingState.StateName;
        public string Reason => "test";
        public bool IsFinal => false;
        public bool IgnoreJobLoadException => false;

        public Dictionary<string, string> SerializeData() => new()
        {
            ["ServerId"] = serverId,
            ["StartedAt"] = JobHelper.SerializeDateTime(startedAt)
        };
    }

    [Test]
    public async Task APictureOfABusyServer_TakesFewIndexedStatements()
    {
        var server = await MariaDbServer.GetAsync();
        await using var database = await server.CreateDatabaseAsync("jobsnapshot");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        var storage = Storage();
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        var now = DateTime.UtcNow;

        using (var connection = storage.GetConnection())
            connection.AnnounceServer("box:jobs:1",
                new Hangfire.Server.ServerContext { Queues = ["tasks", "default"], WorkerCount = Workers });
        var running = Enumerable.Range(0, Workers)
            .Select(i => client.Create(() => MonitoredJobs.Say(null), new Running("box:jobs:1", now.AddMinutes(-i))))
            .ToList();
        for (var i = 0; i < Waiting; i++)
            client.Create(() => MonitoredJobs.Say(null), new EnqueuedState("builds"));
        var recurring = new RecurringJobManager(storage, new JobFilterProviderCollection(new JobFilterCollection()));
        foreach (var id in RecurringJobIds.Owned)
            recurring.AddOrUpdate(id, () => MonitoredJobs.Say(null), "0 3 * * *");

        using (var scope = services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            await context.Database.MigrateAsync();
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            context.JobIndices.AddRange(Tasks(running, now));
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlRawAsync("ANALYZE TABLE JobIndices");
        }

        var monitor = new HangfireJobsMonitor(storage, Configuration(), TablesPrefix);

        async Task<(Models.DTO.JobsSnapshotDto Picture, double Milliseconds)> ReadAsync(Func<Task<Models.DTO.JobsSnapshotDto>> reader)
        {
            var watch = Stopwatch.StartNew();
            var picture = await reader();
            return (picture, watch.Elapsed.TotalMilliseconds);
        }

        using var read = services.CreateScope();
        var snapshot = JobsSnapshotScenarios.Reader(monitor,
            new JobIndexQuery(read.ServiceProvider.GetRequiredService<RegistryContext>()),
            index => index.AddHostDbContext<RegistryContext>(DbProvider.Mysql, database.ConnectionString)
                .AddScoped<IJobIndexQuery, JobIndexQuery>(), TimeProvider.System);

        // The first picture also reads the slow inputs; the next ones are what the timer costs
        var before = await SelectsAsync();
        var first = await ReadAsync(snapshot);
        var firstSelects = await SelectsAsync() - before;

        await LogStatementsAsync(true);
        var second = await ReadAsync(snapshot);
        await LogStatementsAsync(false);
        var statements = await StatementsAsync();

        before = await SelectsAsync();
        var times = new List<double>();
        for (var i = 0; i < 40; i++)
            times.Add((await ReadAsync(snapshot)).Milliseconds);
        var warmSelects = (await SelectsAsync() - before) / 40.0;
        times.Sort();

        TestContext.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"first picture: {firstSelects} statements, {first.Milliseconds:F1} ms; " +
            $"next ones: {warmSelects} statements, median {times[20]:F1} ms, p95 {times[37]:F1} ms"));

        var counts = second.Picture.Counts;
        (counts.BusyWorkers, counts.TotalWorkers, counts.Enqueued, counts.WaitingForSlot, counts.Scheduled,
            counts.Indexing).ShouldBe((Workers, Workers, Waiting, 200, 100, 5));
        (counts.SucceededLastHour, counts.FailedLastHour).ShouldBe((60, 6));
        second.Picture.RunningTotal.ShouldBe(Workers);
        second.Picture.Running.ShouldAllBe(job => job.Kind == "task" && job.Target != null);
        warmSelects.ShouldBeLessThanOrEqualTo(8);

        // Each statement of a picture is served by an index
        foreach (var statement in statements)
        {
            // The job storage is in the database of the test server, the job index in one of its own
            var of = statement.Contains(TablesPrefix, StringComparison.Ordinal) ? Connection : database.ConnectionString;
            foreach (var row in await ExplainAsync(of, statement))
            {
                TestContext.Out.WriteLine($"{row.Table,-24} {row.Type,-8} {row.Key,-40} {row.Rows,6}  {statement[..Math.Min(70, statement.Length)]}");
                // A derived table is the few rows its parts read
                if (of != Connection && !row.Table.StartsWith('<'))
                    row.Type.ShouldNotBe("ALL", statement);
            }
        }
    }

    // A history of 30 days, with 60 ends and 6 failures in the last hour, and the tasks that wait or run now
    private static IEnumerable<JobIndex> Tasks(List<string> running, DateTime now)
    {
        var id = 0;
        JobIndex Row(string state, DateTime since, string? jobId = null) => new()
        {
            JobId = jobId ?? "h" + (++id).ToString(CultureInfo.InvariantCulture), OrgSlug = "org" + id % 20,
            DsSlug = "ds", ToolId = "build", ToolVersion = "1", CurrentState = state, UserId = "u" + id % 50,
            Path = "a/b.tif", CreatedAtUtc = since.AddMinutes(-1), LastStateChangeUtc = since,
            LogTailJson = new string('x', 2000)
        };

        for (var i = 0; i < History; i++)
        {
            var failed = i % 10 == 0;
            // 60 of them within the last hour, the rest spread over the days before
            var at = i < 66 ? now.AddMinutes(-50) : now.AddHours(-2).AddSeconds(-(i * 51));
            var row = Row(i < 66 ? i < 6 ? "Failed" : "Succeeded" : failed ? "Failed" : "Succeeded", at);
            row.ProcessingAtUtc = at.AddSeconds(-30);
            if (row.CurrentState == "Failed") row.FailedAtUtc = at;
            else row.SucceededAtUtc = at;
            yield return row;
        }

        foreach (var (state, count) in new[] { ("Waiting", 200), ("Scheduled", 100), ("Indexing", 5) })
            for (var i = 0; i < count; i++)
                yield return Row(state, now.AddMinutes(-5));

        foreach (var job in running)
        {
            var row = Row("Processing", now.AddMinutes(-5), job);
            row.ProcessingAtUtc = now.AddMinutes(-5);
            yield return row;
        }
    }

    private async Task<long> SelectsAsync()
    {
        await using var connection = new MySqlConnection(Connection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SHOW GLOBAL STATUS LIKE 'Com_select'";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return long.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
    }

    private async Task LogStatementsAsync(bool on)
    {
        if (on)
        {
            await MariaDbServer.ExecuteAsync(Connection, "SET GLOBAL log_output = 'TABLE'");
            await MariaDbServer.ExecuteAsync(Connection, "TRUNCATE TABLE mysql.general_log");
        }

        await MariaDbServer.ExecuteAsync(Connection, $"SET GLOBAL general_log = {(on ? "ON" : "OFF")}");
    }

    private async Task<List<string>> StatementsAsync()
    {
        await using var connection = new MySqlConnection(Connection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONVERT(argument USING utf8mb4) FROM mysql.general_log " +
                              "WHERE command_type IN ('Query', 'Execute') ORDER BY event_time";
        await using var reader = await command.ExecuteReaderAsync();
        var statements = new List<string>();
        while (await reader.ReadAsync())
        {
            var statement = reader.GetString(0).TrimStart();
            if (statement.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                !statement.Contains("general_log", StringComparison.Ordinal))
                statements.Add(statement.ReplaceLineEndings(" "));
        }

        return statements;
    }

    private static async Task<List<(string Table, string Type, string Key, long Rows)>> ExplainAsync(
        string connectionString, string statement)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN " + statement;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string, string, string, long)>();
        while (await reader.ReadAsync())
        {
            string Text(string column) => reader[column] is DBNull ? "-" : Convert.ToString(reader[column],
                CultureInfo.InvariantCulture)!;
            rows.Add((Text("table"), Text("type"), Text("key"),
                reader["rows"] is DBNull ? 0 : Convert.ToInt64(reader["rows"], CultureInfo.InvariantCulture)));
        }

        return rows;
    }
}
