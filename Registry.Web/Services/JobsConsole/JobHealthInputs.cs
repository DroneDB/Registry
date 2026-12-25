using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What the health rules read that changes slowly.</summary>
public sealed record SlowHealthFacts(
    IReadOnlyList<RecurringJobDto> Recurring,
    IReadOnlyList<TableIdHeadroom> Tables,
    IReadOnlyList<JobHostDiskDto> Disks,
    IReadOnlyDictionary<string, double> RunP95,
    IReadOnlyList<JobHostHeartbeat> Hosts);

/// <summary>
/// The inputs of the health rules that change slowly, so they are not read for every live picture: the recurring jobs
/// and the job hosts every 15 seconds, the disks every minute, the ids of the tables of the job storage once an hour.
/// The usual run time of the tools is asked for every minute (<see cref="JobMetricsService"/> keeps it for an hour).
/// The reads of every 15 seconds are a part of what the pictures cost, so <see cref="CurrentAsync"/> makes them; the
/// rare ones are not, so <see cref="RefreshAsync"/> makes them before a picture.
/// One that can not be read keeps its last value: a problem of one input never hides the live picture.
/// </summary>
public sealed class JobHealthInputs
{
    private readonly Slow<IReadOnlyList<RecurringJobDto>> _recurring;
    private readonly Slow<IReadOnlyList<JobHostDiskDto>> _disks;
    private readonly Slow<IReadOnlyList<JobHostHeartbeat>> _hosts;
    private readonly Slow<IReadOnlyList<TableIdHeadroom>> _tables;
    private readonly Slow<IReadOnlyDictionary<string, double>> _runP95;

    public JobHealthInputs(IJobsMonitor monitor, RecurringJobsReader recurring, IOptions<StorageOptions> storage,
        JobMetricsService metrics, JobHostHeartbeats heartbeats, TimeProvider time, ILogger<JobHealthInputs> log)
    {
        _recurring = new("recurring jobs", TimeSpan.FromSeconds(15), _ => Task.FromResult(recurring.Read()), [], time,
            log);
        _disks = new("storage disks", TimeSpan.FromSeconds(60),
            _ => Task.FromResult(StorageDisks.Of(storage.Value)), [], time, log);
        _hosts = new("job hosts", TimeSpan.FromSeconds(15), async ct => await heartbeats.ListAsync(ct), [], time, log);
        _tables = new("ids of the job storage", TimeSpan.FromHours(1), _ => Task.FromResult(monitor.IdHeadroom()), [],
            time, log);
        _runP95 = new("usual run time of the tools", TimeSpan.FromSeconds(60), metrics.RunP95Async,
            new Dictionary<string, double>(), time, log);
    }

    /// <summary>
    /// The inputs for a picture: the recurring jobs and the job hosts, read again when they are due, and the others as the
    /// last <see cref="RefreshAsync"/> left them. An input that was never read has no values.
    /// </summary>
    public async Task<SlowHealthFacts> CurrentAsync(CancellationToken ct = default)
    {
        await _recurring.RefreshAsync(wait: true, ct);
        await _hosts.RefreshAsync(wait: true, ct);
        return new(_recurring.Value, _tables.Value, _disks.Value, _runP95.Value, _hosts.Value);
    }

    /// <summary>
    /// Reads the rare inputs that are due: the ids of the tables, the disks and the usual run time of the tools. That time
    /// comes from the tasks of 30 days, so nobody waits for it: a refresh starts its read, and the first refresh after the
    /// end of the read takes the value.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _tables.RefreshAsync(wait: true, ct);
        await _disks.RefreshAsync(wait: true, ct);
        await _runP95.RefreshAsync(wait: false, ct);
    }

    // One refresh at a time: only the reader of the live picture asks, and its reads never overlap. A value changes only
    // in a refresh, also when its read ended before
    private sealed class Slow<T>(string what, TimeSpan lifetime, Func<CancellationToken, Task<T>> read, T none,
        TimeProvider time, ILogger log)
    {
        private DateTimeOffset? _readAt;
        private Task<T>? _reading;

        public T Value { get; private set; } = none;

        public async Task RefreshAsync(bool wait, CancellationToken ct)
        {
            if (_reading == null)
            {
                var now = time.GetUtcNow();
                if (_readAt is { } at && now - at < lifetime)
                    return;

                // Also when it fails: it is tried again after the same time, not at every picture
                _readAt = now;
                _reading = BestEffort.GetAsync(() => read(ct), ex =>
                {
                    log.LogWarning(ex, "Cannot read the {Input} for the jobs console", what);
                    return Value;
                }, ct);
            }

            if (!wait && !_reading.IsCompleted)
                return;

            var reading = _reading;
            _reading = null;
            Value = await reading;
        }
    }
}
