using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// On the MariaDB production runs (<see cref="MariaDbServer"/>, <c>mariadb:10.6</c>, databases created with
/// <c>latin1_general_ci</c>): the same checks as <c>JobIndexColumnsMigrationTests</c> (Registry.Web.UnitTest) on
/// SQLite. Here the text columns must be <c>utf8mb4</c> although the database is not, and the waiting flag a
/// <c>tinyint(1)</c> with the default <c>0</c>. The count of attempts is also written here by both writers of a state,
/// and a row is reset for a re-queue: MariaDB evaluates the assignments of an update in their order, which SQLite does
/// not.
/// Set <c>REGISTRY_TEST_MYSQL_CONNECTION</c> to a root connection string to run it against another server (MySQL 8).
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~JobIndexColumnsMigrationMariaDbTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
[Category(TestCategories.Network)]
public class JobIndexColumnsMigrationMariaDbTests
{
    private const string LegacyJobId = "job-before-the-migration";

    /// <summary>The columns of the migration, with their MySQL type.</summary>
    private static readonly Dictionary<string, string> Columns = new()
    {
        ["ErrorMessage"] = "varchar(2048)", ["OutputPathsJson"] = "longtext", ["TargetLabel"] = "varchar(256)",
        ["WaitingForNode"] = "tinyint(1)", ["CancelledBy"] = "varchar(128)", ["WriteRecordJson"] = "longtext",
        ["AttemptCount"] = "int"
    };

    /// <summary>The indexes of the later migration, by their columns.</summary>
    private static readonly string[] Indexes = ["CurrentState,ProcessingAtUtc", "SucceededAtUtc", "FailedAtUtc"];

    private MariaDbServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await MariaDbServer.GetAsync();

    private static RegistryContext Context(ServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<RegistryContext>();

    private static string ColumnsMigration(DbContext context) =>
        context.Database.GetMigrations().Single(m => m.EndsWith("_AddTaskRecordColumns", StringComparison.Ordinal));

    private static string PreviousMigration(DbContext context) =>
        context.Database.GetMigrations().TakeWhile(m => m != ColumnsMigration(context)).Last();

    /// <summary>Migrates an empty database to the migration before the columns and stores a task with the old schema.</summary>
    private static async Task SeedLegacyJobAsync(RegistryContext context)
    {
        await context.GetService<IMigrator>().MigrateAsync(PreviousMigration(context));
        await context.Database.ExecuteSqlRawAsync(
            $"INSERT INTO JobIndices (JobId, OrgSlug, DsSlug, CurrentState, CreatedAtUtc, ToolId, ToolVersion) VALUES ('{LegacyJobId}', 'org', 'ds', 'Deleted', '2026-01-05 00:00:00', 'build', '1')");
    }

    private static async Task<List<ColumnRow>> JobIndexColumnsAsync(RegistryContext context) =>
        await context.Database
            .SqlQueryRaw<ColumnRow>(
                "SELECT COLUMN_NAME AS Name, COLUMN_TYPE AS Type, COLUMN_DEFAULT AS DefaultValue, CHARACTER_SET_NAME AS CharSet " +
                "FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'JobIndices'")
            .ToListAsync();

    /// <summary>The columns of each index of the table, comma separated, in the order of the index.</summary>
    private static async Task<List<string>> JobIndexIndexesAsync(RegistryContext context) =>
        await context.Database
            .SqlQueryRaw<string>(
                "SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) AS Value FROM information_schema.STATISTICS " +
                "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'JobIndices' GROUP BY INDEX_NAME")
            .ToListAsync();

    /// <summary>A task written through the model keeps every new value, text outside latin1 included.</summary>
    private static async Task AssertTheColumnsRoundTripAsync(Func<RegistryContext> context)
    {
        var jobId = $"job-{Guid.NewGuid():N}";
        var message = "Échec: 東京 " + new string('m', 2048 - "Échec: 東京 ".Length);
        await using (var write = context())
        {
            write.JobIndices.Add(new JobIndex
            {
                JobId = jobId, OrgSlug = "org", DsSlug = "ds", CreatedAtUtc = DateTime.UtcNow,
                ErrorMessage = message, OutputPathsJson = "[\"a/東京.tif\"]", TargetLabel = "東京.tif",
                WaitingForNode = true, CancelledBy = "user-id", WriteRecordJson = "{\"paths\":[]}", AttemptCount = 3
            });
            await write.SaveChangesAsync();
        }

        await using var read = context();
        var job = await read.JobIndices.AsNoTracking().SingleAsync(j => j.JobId == jobId);
        job.ErrorMessage.ShouldBe(message);
        job.OutputPathsJson.ShouldBe("[\"a/東京.tif\"]");
        job.TargetLabel.ShouldBe("東京.tif");
        job.WaitingForNode.ShouldBeTrue();
        job.CancelledBy.ShouldBe("user-id");
        job.WriteRecordJson.ShouldBe("{\"paths\":[]}");
        job.AttemptCount.ShouldBe(3);
    }

    [Test]
    public async Task Up_AddsTheColumns_AndATaskStoredBeforeItReadsNullAndNotWaiting()
    {
        await using var database = await _server.CreateDatabaseAsync("jobindexcolumnsmariadb_up");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        await SeedLegacyJobAsync(context);

        await context.GetService<IMigrator>().MigrateAsync();

        var columns = (await JobIndexColumnsAsync(context)).ToDictionary(c => c.Name);
        foreach (var (name, type) in Columns)
        {
            columns.ShouldContainKey(name);
            // MariaDB names the display width of an int, MySQL 8 does not
            columns[name].Type.Replace("int(11)", "int").ShouldBe(type, name);
            if (name is not ("WaitingForNode" or "AttemptCount"))
                columns[name].CharSet.ShouldBe("utf8mb4", name);
        }
        columns["WaitingForNode"].DefaultValue.ShouldBe("0");

        var legacy = await context.JobIndices.AsNoTracking().SingleAsync(j => j.JobId == LegacyJobId);
        legacy.ErrorMessage.ShouldBeNull();
        legacy.OutputPathsJson.ShouldBeNull();
        legacy.TargetLabel.ShouldBeNull();
        legacy.WaitingForNode.ShouldBeFalse();
        legacy.CancelledBy.ShouldBeNull();
        legacy.WriteRecordJson.ShouldBeNull();
        legacy.CurrentState.ShouldBe("Deleted");
        legacy.AttemptCount.ShouldBeNull();
        Indexes.ShouldBeSubsetOf(await JobIndexIndexesAsync(context));

        await AssertTheColumnsRoundTripAsync(() => Context(services));
        context.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public async Task Down_DropsTheColumns_AndUpRunsAgain()
    {
        await using var database = await _server.CreateDatabaseAsync("jobindexcolumnsmariadb_down");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        using var context = Context(services);
        await SeedLegacyJobAsync(context);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync();

        await migrator.MigrateAsync(PreviousMigration(context));
        var names = (await JobIndexColumnsAsync(context)).Select(c => c.Name).ToList();
        names.ShouldNotContain(n => Columns.ContainsKey(n));
        names.ShouldContain("ErrorType");
        (await JobIndexIndexesAsync(context)).ShouldNotContain(columns => Indexes.Contains(columns));
        (await context.Database.SqlQueryRaw<string>("SELECT JobId AS Value FROM JobIndices").ToListAsync())
            .ShouldBe([LegacyJobId], "Down keeps the rows");

        await migrator.MigrateAsync();
        Columns.Keys.ShouldBeSubsetOf((await JobIndexColumnsAsync(context)).Select(c => c.Name));
        Indexes.ShouldBeSubsetOf(await JobIndexIndexesAsync(context));
        await AssertTheColumnsRoundTripAsync(() => Context(services));
    }

    [Test]
    public async Task AttemptCount_IsOneMoreForEachChangeIntoProcessing_WithBothWriters()
    {
        await using var database = await _server.CreateDatabaseAsync("jobindexattemptsmariadb");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        await using var context = Context(services);
        await context.Database.MigrateAsync();
        var writer = new JobIndexWriter(context, NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>());

        var number = 0;
        foreach (var history in JobAttemptHistories.Cases())
        foreach (var conditional in new[] { false, true })
        {
            var (before, states, after) =
                ((int?)history.Arguments[0], (string[])history.Arguments[1]!, (int?)history.Arguments[2]);
            var jobId = $"job-{number++}";
            await using (var write = Context(services))
            {
                write.JobIndices.Add(new JobIndex
                {
                    JobId = jobId, OrgSlug = "org", DsSlug = "ds", CreatedAtUtc = DateTime.UtcNow,
                    CurrentState = states[0], AttemptCount = before
                });
                await write.SaveChangesAsync();
            }

            await JobAttemptHistories.ApplyAsync(writer, jobId, states, conditional);

            await using var read = Context(services);
            (await read.JobIndices.AsNoTracking().SingleAsync(j => j.JobId == jobId)).AttemptCount
                .ShouldBe(after, $"{string.Join(", ", states)} (conditional: {conditional})");
        }
    }

    [TestCase("Failed", null)]
    [TestCase("Enqueued", "u-admin")]
    public async Task ARequeue_ClearsWhoCancelledTheFailedRunOnly(string state, string? cancelledBy)
    {
        await using var database = await _server.CreateDatabaseAsync("jobindexrequeuemariadb");
        await using var services = HostDbContexts.Build<RegistryContext>(DbProvider.Mysql, database.ConnectionString);
        await using var context = Context(services);
        await context.Database.MigrateAsync();
        context.JobIndices.Add(new JobIndex
        {
            JobId = "job", OrgSlug = "org", DsSlug = "ds", CreatedAtUtc = DateTime.UtcNow, CurrentState = state,
            CancelledBy = "u-admin"
        });
        await context.SaveChangesAsync();

        await new JobIndexWriter(context, NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>())
            .ResetForRequeueAsync("job", DateTime.UtcNow);

        await using var read = Context(services);
        var row = await read.JobIndices.AsNoTracking().SingleAsync();
        (row.CurrentState, row.CancelledBy).ShouldBe(("Enqueued", cancelledBy));
    }

    public sealed record ColumnRow(string Name, string Type, string? DefaultValue, string? CharSet);
}
