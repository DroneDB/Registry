using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Filters;
using Registry.Web.Hosting;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Jobs;
using Registry.Web.Utilities;
using Registry.Web.Services.Ports;

namespace Registry.Web.Test.Support;

/// <summary>
/// The real parts of the slots of a user, wired as a host wires them: an InMemory Hangfire storage, a job index on a
/// SQLite file (every context has its own connection, so threads may use it at once), the filters of the job index and of
/// the release on the client, the enqueuer that publishes a task and the slots service. The storage and the database
/// can be given, so that a second environment over them is the restart of the services.
/// </summary>
public sealed class UserSlotsEnv : IDisposable
{
    public const string Org = "org";
    public const string Ds = "ds";
    public const string User = "user-1";

    private static readonly InMemoryStorageOptions GuidIds = new() { IdType = InMemoryStorageIdType.Guid };
    private readonly IStateHandler[] _previousHandlers;
    private readonly bool _ownsStorage;
    private readonly bool _ownsDb;
    private readonly ServiceProvider _services;

    public JobStorage Storage { get; }
    public TestDb<RegistryContext> Db { get; }
    public BackgroundJobClient Client { get; }
    public UserTaskSlots Slots { get; }
    public UserSlotLock Lock { get; }
    public IndexedJobEnqueuer Enqueuer { get; }
    public RecordingLogger<UserTaskSlots> SlotsLog { get; } = new();
    public RecordingLogger<UserSlotReleaseFilter> FilterLog { get; } = new();
    public ProcessingPlatformSettings Settings { get; }

    public UserSlotsEnv(int limit = 3, JobStorage? storage = null, TestDb<RegistryContext>? db = null,
        IConfiguration? configuration = null)
    {
        _previousHandlers = GlobalStateHandlers.Handlers.ToArray();
        IndexingStateHandler.EnsureRegistered();

        _ownsStorage = storage is null;
        _ownsDb = db is null;
        Storage = storage ?? new InMemoryStorage(GuidIds);
        Db = db ?? TestDb.CreateFile<RegistryContext>();
        Settings = new ProcessingPlatformSettings { MaxConcurrentTasksPerUser = limit };

        var options = Db.Options;
        _services = new ServiceCollection()
            .AddScoped(_ => new RegistryContext(options))
            .AddScoped<IJobIndexQuery, JobIndexQuery>()
            .AddSingleton<IUserTaskSlots>(_ => Slots!)
            .AddScoped<IJobIndexWriter>(sp => new JobIndexWriter(sp.GetRequiredService<RegistryContext>(),
                NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>()))
            .BuildServiceProvider();
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();

        // The slots service is built after the services it reads through (the filter asks for it by its scope)
        // The client holds the filters the host installs, the release one after the index one; its slots service
        // changes the state of other jobs through that same client, as the host's does
        var filters = new JobFilterCollection();
        Client = new BackgroundJobClient(Storage, filters);
        Lock = new UserSlotLock(Storage, configuration);
        Slots = new UserTaskSlots(Client, scopes, Microsoft.Extensions.Options.Options.Create(Settings), Lock, SlotsLog);
        filters.Add(new JobIndexStateFilter(scopes, NullLogger<JobIndexStateFilter>.Instance));
        filters.Add(new UserSlotReleaseFilter(scopes, FilterLog));

        Enqueuer = new IndexedJobEnqueuer(Client, scopes, NullLogger<IndexedJobEnqueuer>.Instance, Storage, Slots);
    }

    public IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    public static IndexPayload Payload(string user = User, string tool = "raster-export", string org = Org,
        string ds = Ds, string? path = null) =>
        new(org, ds, null, user, JobQueues.Tasks, path, tool, "1");

    /// <summary>Submits a task as the host does: created in Indexing, published under the lock of its user.</summary>
    public string Submit(string user = User, string tool = "raster-export", string org = Org, string ds = Ds) =>
        Enqueuer.Enqueue<HealthCheckJob>(j => j.Ping(null), Payload(user, tool, org, ds));

    public string[] Submit(int count, string user = User) => [.. Enumerable.Range(0, count).Select(_ => Submit(user))];

    /// <summary>A worker takes the task.</summary>
    public void Process(string jobId) =>
        Client.ChangeState(jobId, new WorkerState(), EnqueuedState.StateName).ShouldBeTrueOrThrow();

    /// <summary>A worker ends the task it took: its end is the trigger of the start of the waiting ones.</summary>
    public void Succeed(string jobId) =>
        Client.ChangeState(jobId, new SucceededState(null, 0, 0), ProcessingState.StateName).ShouldBeTrueOrThrow();

    /// <summary>Takes the task and ends it.</summary>
    public void Run(string jobId)
    {
        Process(jobId);
        Succeed(jobId);
    }

    public string? HangfireState(string jobId)
    {
        using var connection = Storage.GetConnection();
        return connection.GetStateData(jobId)?.Name;
    }

    public JobIndex? Row(string jobId)
    {
        using var db = new RegistryContext(Db.Options);
        return db.JobIndices.AsNoTracking().FirstOrDefault(x => x.JobId == jobId);
    }

    public string? RowState(string jobId) => Row(jobId)?.CurrentState;

    /// <summary>How many tasks of the user hold a slot, by the job index.</summary>
    public int Occupied(string user = User) => Count(user, TaskStateCatalog.Slot);

    /// <summary>How many tasks of the user hold a slot that a worker may take or run (no Created, no Indexing).</summary>
    public int Published(string user = User) => Count(user, [EnqueuedState.StateName, ScheduledState.StateName,
        ProcessingState.StateName]);

    public int Waiting(string user = User) => Count(user, [WaitingState.StateName]);

    private int Count(string user, string[] states)
    {
        using var db = new RegistryContext(Db.Options);
        return db.JobIndices.AsNoTracking().Where(UserTasks.AreUserTasks)
            .Count(x => x.UserId == user && states.Contains(x.CurrentState));
    }

    /// <summary>The ids of the user's tasks in <paramref name="state"/>, oldest first.</summary>
    public string[] InState(string state, string user = User)
    {
        using var db = new RegistryContext(Db.Options);
        return [.. db.JobIndices.AsNoTracking().Where(x => x.UserId == user && x.CurrentState == state)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.JobId).Select(x => x.JobId)];
    }

    /// <summary>How many times the job entered <paramref name="state"/>, by its history in the job store.</summary>
    public int Entered(string jobId, string state) =>
        Storage.GetMonitoringApi().JobDetails(jobId).History.Count(h => h.StateName == state);

    public void Dispose()
    {
        _services.Dispose();
        if (_ownsDb)
            Db.Dispose();
        if (_ownsStorage)
            (Storage as IDisposable)?.Dispose();
        GlobalStateHandlers.Handlers.Clear();
        foreach (var handler in _previousHandlers)
            GlobalStateHandlers.Handlers.Add(handler);
    }
}

/// <summary>Records what a service logs: the level and the text of each call.</summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    /// <summary>The calls so far.</summary>
    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_entries)
                return [.. _entries];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
            _entries.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>The state of a task a worker runs (the name of Hangfire's, which a test cannot build without a server).</summary>
public sealed class WorkerState : IState
{
    public string Name => ProcessingState.StateName;
    public string Reason => "test";
    public bool IsFinal => false;
    public bool IgnoreJobLoadException => false;
    public Dictionary<string, string> SerializeData() => [];
}

public static class UserSlotsEnvExtensions
{
    /// <summary>A state change a test makes must be accepted: a rejected one is a fault of the test.</summary>
    public static void ShouldBeTrueOrThrow(this bool accepted)
    {
        if (!accepted)
            throw new InvalidOperationException("The job store rejected a state change the test needs");
    }
}
