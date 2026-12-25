using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// The row a job host writes about itself (<see cref="JobHostHeartbeatService"/>, <see cref="JobHostHeartbeats"/>), on
/// SQLite; its MariaDB counterpart is in <c>JobsStorageMariaDbTests</c> (Registry.Web.IntegrationTest).
/// </summary>
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class JobHostHeartbeatTests
{
    // What another process does between the look for a row and its write
    private sealed class Meanwhile : SaveChangesInterceptor
    {
        public Func<Task>? Next { get; set; }
        public SemaphoreSlim Saved { get; } = new(0);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var other = Next;
            Next = null;
            if (other != null) await other();
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Saved.Release();
            return ValueTask.FromResult(result);
        }
    }

    private readonly FakeTime _time = new(new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
    private readonly Meanwhile _meanwhile = new();
    private readonly RecordingLogger<JobHostHeartbeatService> _log = new();
    private string _root = null!;
    private ServiceProvider _services = null!;
    private JobHostHeartbeats _table = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("jobhostheartbeat-").FullName;
        _services = new ServiceCollection()
            .AddDbContext<RegistryContext>(options => options
                .UseSqlite($"Data Source={Path.Combine(_root, "registry.db")}")
                .AddInterceptors(_meanwhile))
            .BuildServiceProvider();
        _table = new JobHostHeartbeats(_services.GetRequiredService<IServiceScopeFactory>(), _time);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private async Task WithContextAsync(Func<RegistryContext, Task> work)
    {
        await using var scope = _services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
    }

    private Task CreateSchemaAsync() => WithContextAsync(context => context.Database.EnsureCreatedAsync());

    private async Task<List<JobHostHeartbeat>> StoredAsync()
    {
        List<JobHostHeartbeat> rows = [];
        await WithContextAsync(async context =>
            rows = await context.JobHostHeartbeats.AsNoTracking().OrderBy(h => h.Machine).ToListAsync());
        return rows;
    }

    private JobHostHeartbeat Row(string machine, string version = "1") => new()
    {
        Machine = machine, Role = "Default", Version = version, DisksJson = "[]",
        StartedAtUtc = _time.Now, UpdatedAtUtc = _time.Now
    };

    private JobHostHeartbeatService Writer()
    {
        var budget = HostResourceBudget.Create(InstanceType.Default, new HostFacts(8, 16L << 30),
            new HostResourceOptions(), new DdbRuntimeOptions(), _ => null);
        return new JobHostHeartbeatService(_table, new HostResourceReader(Mock.Of<IFileSystem>(), budget, _time), budget,
            Microsoft.Extensions.Options.Options.Create(new StorageOptions { DatasetsPath = _root }), _time, _log);
    }

    private int Warnings => _log.Entries.Count(entry => entry.Level == LogLevel.Warning);

    [Test]
    public async Task TheHost_WritesItsRowEveryFifteenSeconds_AndACleanStopRemovesIt()
    {
        await CreateSchemaAsync();
        using var writer = Writer();
        var start = _time.Now;

        await writer.StartAsync(CancellationToken.None);
        (await _meanwhile.Saved.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();
        _time.Advance(JobHostHeartbeatService.Interval);
        (await _meanwhile.Saved.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        var row = (await StoredAsync()).ShouldHaveSingleItem();
        (row.Machine, row.Role, row.Cores, row.StartedAtUtc, row.UpdatedAtUtc).ShouldBe(
            (Environment.MachineName.ToLowerInvariant(), "Default", 8, start, start.AddSeconds(15)));
        row.Version.ShouldStartWith(RegistryVersion.Current!);
        row.BudgetJson.ShouldNotBeNull().ShouldContain("HeavyWorkers");
        row.DisksJson.ShouldContain("datasets");

        // The host's shutdown time has run out already: the row goes all the same
        await writer.StopAsync(new CancellationToken(canceled: true));

        (await StoredAsync()).ShouldBeEmpty();
        Warnings.ShouldBe(0);
    }

    [Test]
    public async Task TheRowOfALostHost_IsKeptADay_ThenAnotherHostRemovesIt()
    {
        await CreateSchemaAsync();
        await _table.WriteAsync(Row("dead"));

        _time.Advance(JobHostHeartbeats.Kept - TimeSpan.FromMinutes(1));
        await _table.WriteAsync(Row("alive"));
        (await _table.ListAsync()).Select(h => h.Machine).ShouldBe(["alive", "dead"]);

        _time.Advance(TimeSpan.FromMinutes(2));
        // Not listed any more, also when no other host is there to remove it
        (await _table.ListAsync()).Select(h => h.Machine).ShouldBe(["alive"]);
        await _table.WriteAsync(Row("alive"));

        (await StoredAsync()).Select(h => h.Machine).ShouldBe(["alive"]);
    }

    [Test]
    public async Task AFailingWrite_IsLoggedOnce_UntilItWorksAgain()
    {
        // A node that started before the web server migrated: no table yet
        using var writer = Writer();
        await writer.BeatAsync();
        await writer.BeatAsync();
        Warnings.ShouldBe(1);

        await CreateSchemaAsync();
        for (var i = 0; i < 25; i++)
            await writer.BeatAsync();
        (await StoredAsync()).Count.ShouldBe(1);
        Warnings.ShouldBe(1);

        await WithContextAsync(context => context.Database.ExecuteSqlRawAsync("DROP TABLE JobHostHeartbeats"));
        await writer.BeatAsync();
        await writer.StopAsync(CancellationToken.None);

        Warnings.ShouldBe(2);
    }

    [Test]
    public async Task TwoProcessesOfOneMachine_ShareTheRow_TheLastWriterWinning()
    {
        await CreateSchemaAsync();

        _meanwhile.Next = () => WithContextAsync(async other =>
        {
            other.JobHostHeartbeats.Add(Row("box", "other"));
            await other.SaveChangesAsync();
        });
        await _table.WriteAsync(Row("box", "added meanwhile"));
        (await StoredAsync()).ShouldHaveSingleItem().Version.ShouldBe("added meanwhile");

        _meanwhile.Next = () => _table.RemoveAsync("box");
        await _table.WriteAsync(Row("box", "removed meanwhile"));
        (await StoredAsync()).ShouldHaveSingleItem().Version.ShouldBe("removed meanwhile");
    }
}
