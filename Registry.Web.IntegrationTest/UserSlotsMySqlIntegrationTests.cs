using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.MySql;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MySqlConnector;
using NUnit.Framework;
using Registry.Test.Common;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Initialization;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The slots of a user on the shipped MySQL job storage and its session locks, as production runs them: a task over the
/// limit waits in a state of the persistent store, the end of a task starts the oldest waiting one from inside the state
/// filter of that end (a state change of another job made while the apply of the first is open), three ends at once
/// never put more than three tasks in the slots, and a waiting task survives the restart of the services. Each test owns
/// only its random table prefix on the shared MariaDB server (<see cref="MariaDbServer"/>, Docker).
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~UserSlotsMySqlIntegrationTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Network)]
public class UserSlotsMySqlIntegrationTests
{
    private string _connection = null!;
    private string _prefix = null!;
    private MySqlStorage _storage = null!;
    private IConfiguration _configuration = null!;
    private UserSlotsEnv _env = null!;
    private JobStorage? _previousStorage;
    private bool _initialized;

    [SetUp]
    public async Task SetUp()
    {
        _connection = (await MariaDbServer.GetAsync()).ConnectionString;
        _prefix = "slots" + Guid.NewGuid().ToString("N")[..12];
        try { _previousStorage = JobStorage.Current; }
        catch (InvalidOperationException) { _previousStorage = null; }
        _initialized = true;

        _storage = new MySqlStorage(_connection, MariaDbServer.HangfireStorageOptions(_prefix));
        JobStorage.Current = _storage;
        GlobalConfiguration.Configuration.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings();
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{MagicStrings.HangfireConnectionName}"] = _connection
        }).Build();
        _env = new UserSlotsEnv(storage: _storage, configuration: _configuration);
    }

    [TearDown]
    public async Task TearDown()
    {
        if (!_initialized) return;
        _env.Dispose();
        if (_previousStorage != null) JobStorage.Current = _previousStorage;
        _storage.Dispose();
        _env.Db.Dispose();

        await using var connection = new MySqlConnection(_connection);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE()";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (reader.GetString(0).StartsWith(_prefix, StringComparison.Ordinal))
                    tables.Add(reader.GetString(0));
        }

        foreach (var table in tables)
        {
            await using var c = connection.CreateCommand();
            c.CommandText = "SET FOREIGN_KEY_CHECKS=0; DROP TABLE `" + table.Replace("`", "``") + "`; SET FOREIGN_KEY_CHECKS=1;";
            await c.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _initialized = false;
    }

    [Test]
    public void ATaskOverTheLimit_Waits_AndTheEndOfATask_StartsItFromInsideTheStateFilter()
    {
        var ids = _env.Submit(5);

        _env.HangfireState(ids[3]).ShouldBe(WaitingState.StateName);
        _env.RowState(ids[3]).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3);

        _env.Run(ids[0]);

        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.HangfireState(ids[4]).ShouldBe(WaitingState.StateName);
    }

    [Test]
    public async Task ThreeEndsAtOnce_WithFiveWaiting_StartThreeOnce_AndNeverExceedTheLimit()
    {
        var ids = _env.Submit(8);
        foreach (var id in ids[..3])
            _env.Process(id);

        var peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, _env.Published());
                await Task.Yield();
            }
        });
        using var go = new ManualResetEventSlim();
        var ends = ids[..3].Select(id => Task.Run(() =>
        {
            go.Wait();
            _env.Succeed(id);
        })).ToArray();
        go.Set();
        await Task.WhenAll(ends);
        await stop.CancelAsync();
        await sampler;

        peak.ShouldBeLessThanOrEqualTo(3);
        _env.InState("Enqueued").ShouldBe(ids[3..6]);
        _env.InState("Waiting").ShouldBe(ids[6..]);
        foreach (var id in ids[3..6])
        {
            _env.Entered(id, "Enqueued").ShouldBe(1, $"{id} starts once");
            _env.HangfireState(id).ShouldBe("Enqueued");
        }
    }

    [Test]
    public async Task AWaitingTask_SurvivesTheRestart_AndStartsAtBootWhileASlotIsFree()
    {
        var ids = _env.Submit(4);
        // Two tasks end while no host runs: no filter sees it
        var down = new BackgroundJobClient(_storage, new Hangfire.Common.JobFilterCollection());
        down.ChangeState(ids[0], new WorkerState(), EnqueuedState.StateName).ShouldBeTrue();
        down.ChangeState(ids[0], new SucceededState(null, 0, 0), ProcessingState.StateName).ShouldBeTrue();
        using (var context = new Registry.Web.Data.RegistryContext(_env.Db.Options))
        {
            var row = context.JobIndices.Single(j => j.JobId == ids[0]);
            row.CurrentState = "Succeeded";
            context.SaveChanges();
        }

        // The services are built again over the same store, as a new process builds them
        using var restarted = new UserSlotsEnv(storage: _storage, db: _env.Db, configuration: _configuration);
        restarted.HangfireState(ids[3]).ShouldBe(WaitingState.StateName);

        using var db = new Registry.Web.Data.RegistryContext(_env.Db.Options);
        var sync = new JobIndexSyncService(new JobIndexQuery(db),
            new JobIndexWriter(db, NullLogger<JobIndexWriter>.Instance, Mock.Of<Registry.Web.Services.Caching.IRecordCache>()),
            _storage, NullLogger<JobIndexSyncService>.Instance, null, restarted.Slots);
        await new UserSlotsStartupTask(new JobIndexQuery(db), restarted.Slots, sync, NullLogger<UserSlotsStartupTask>.Instance)
            .ExecuteAsync(CancellationToken.None);

        restarted.HangfireState(ids[3]).ShouldBe("Enqueued");
        restarted.RowState(ids[3]).ShouldBe("Enqueued");
        restarted.Entered(ids[3], "Enqueued").ShouldBe(1);
    }

    /// <summary>
    /// The job store keeps the time of a state to the microsecond (datetime(6)), as the job index does: a task whose end
    /// never reached the index, in the same second as its row last changed, is reconciled by the synchronization and frees
    /// its slot.
    /// </summary>
    [Test]
    public async Task ARowChangedLessThanOneSecondBeforeItsJobEnded_IsStillReconciled()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        // The last change of the row, by the clock of the host, right before the job ends in the same second; the end
        // reaches the job store and not the index (no filter)
        var changed = DateTime.UtcNow;
        new BackgroundJobClient(_storage, new Hangfire.Common.JobFilterCollection())
            .ChangeState(ids[0], new SucceededState(null, 0, 0), ProcessingState.StateName).ShouldBeTrue();
        using (var context = new Registry.Web.Data.RegistryContext(_env.Db.Options))
        {
            context.JobIndices.Single(j => j.JobId == ids[0]).LastStateChangeUtc = changed;
            context.SaveChanges();
        }

        using var db = new Registry.Web.Data.RegistryContext(_env.Db.Options);
        var sync = new JobIndexSyncService(new JobIndexQuery(db),
            new JobIndexWriter(db, NullLogger<JobIndexWriter>.Instance, Mock.Of<Registry.Web.Services.Caching.IRecordCache>()),
            _storage, NullLogger<JobIndexSyncService>.Instance, null, _env.Slots);

        (await sync.SyncAsync()).Freed.ShouldBe(1);

        _env.RowState(ids[0]).ShouldBe("Succeeded");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
    }
}
