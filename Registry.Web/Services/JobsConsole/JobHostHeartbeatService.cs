using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// Writes the row of this host in the registry database while it runs job servers, and removes it when the host stops
/// cleanly, so a row that stops changing means a lost host. A write that fails never stops the host or its job servers.
/// </summary>
public sealed class JobHostHeartbeatService(JobHostHeartbeats table, HostResourceReader resources,
    HostResourceBudget budget, IOptions<StorageOptions> storage, TimeProvider time,
    ILogger<JobHostHeartbeatService> log) : BackgroundService
{
    /// <summary>How often the row is written.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan RemovalLimit = TimeSpan.FromSeconds(5);

    private static readonly string Versions = LibddbVersion.Pinned is { } libddb
        ? $"{RegistryVersion.Current} \u00b7 libddb {libddb}"
        : RegistryVersion.Current ?? string.Empty;

    private readonly DateTime _startedAt = time.GetUtcNow().UtcDateTime;
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            await BeatAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One write of the row; a failure is logged, not thrown.</summary>
    internal Task BeatAsync(CancellationToken ct = default) =>
        AttemptAsync(() => table.WriteAsync(Row(), ct), ct);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // A limit of its own, not the host's: a web server that waited for its responses may have used up the shutdown
        // time already, and the row of a host that stopped cleanly must not be reported as a lost one
        using var limit = new CancellationTokenSource(RemovalLimit, time);
        // The write in progress ends first, or it would put the row back
        await base.StopAsync(limit.Token);
        await AttemptAsync(() => table.RemoveAsync(JobHostHeartbeats.ThisMachine, limit.Token), CancellationToken.None);
    }

    // A failure is logged once, until an attempt works again
    private Task AttemptAsync(Func<Task> work, CancellationToken ct) => BestEffort.RunAsync(async () =>
    {
        await work();
        if (_failing)
            log.LogInformation("The heartbeat of this job host is written again");
        _failing = false;
    }, ex =>
    {
        if (!_failing)
            log.LogWarning(ex, "Cannot write the heartbeat of this job host: it is tried again every {Interval}, " +
                               "and not logged again until it works", Interval);
        _failing = true;
    }, ct);

    private JobHostHeartbeat Row()
    {
        var usage = resources.Read();
        return new JobHostHeartbeat
        {
            Machine = JobHostHeartbeats.ThisMachine,
            Role = budget.Role.ToString(),
            Version = Versions,
            StartedAtUtc = _startedAt,
            UpdatedAtUtc = time.GetUtcNow().UtcDateTime,
            BudgetJson = JsonSerializer.Serialize(ProcessingBudgetDto.Of(budget.Processing)),
            CpuPercent = usage.CpuPercent,
            MemoryUsedBytes = usage.MemoryUsedBytes,
            MemoryTotalBytes = usage.MemoryTotalBytes,
            Load1 = usage.Load1,
            Cores = budget.Machine.Cores,
            DisksJson = JsonSerializer.Serialize(StorageDisks.Of(storage.Value))
        };
    }
}
