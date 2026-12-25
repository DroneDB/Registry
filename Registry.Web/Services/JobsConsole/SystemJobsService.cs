using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>The list of the system jobs of a state, as the request asks for it and as the console shows them.</summary>
public sealed class SystemJobsService(SystemJobScan scan, IJobsMonitor monitor, IJobIndexQuery query)
{
    private static readonly string[] States =
    [
        FailedState.StateName, ProcessingState.StateName, EnqueuedState.StateName, ScheduledState.StateName,
        SucceededState.StateName, DeletedState.StateName
    ];

    /// <param name="state">One of the states the list has; <c>Failed</c> when empty.</param>
    /// <param name="type"><c>recurring</c>, <c>email</c>, <c>cleanup</c> or <c>other</c>; every type when empty.</param>
    /// <param name="queue">Only the jobs of this queue.</param>
    /// <param name="from">Where the read continues: the <c>next</c> of the previous one.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="InvalidFieldException">A value is refused (400).</exception>
    public async Task<SystemJobPageDto> ListAsync(string? state, string? type, string? queue, int from,
        CancellationToken ct = default)
    {
        var filter = new SystemJobFilter(ParseState(state), ParseType(type), string.IsNullOrEmpty(queue) ? null : queue);
        if (from < 0)
            throw new InvalidFieldException("from", "The position to read from can not be negative.");

        var page = await scan.ReadAsync(filter, from, query.GetExistingAsync, ct);
        var retention = monitor.Retention();

        return new SystemJobPageDto(page.Items.Select(job => ToDto(job.Job, job.Description)).ToList(), page.Next,
            page.Scanned,
            new JobRetentionDto(retention.Succeeded?.TotalSeconds, retention.Failed?.TotalSeconds));
    }

    /// <summary>A system job as the console shows it.</summary>
    internal static SystemJobDto ToDto(MonitoredJob job, SystemJobDescription description) =>
        new(job.Id, job.State, description.Type.ToString().ToLowerInvariant(), description.Name, description.Parameter,
            job.RecurringJobId, job.Queue, job.StateAt, job.Duration?.TotalSeconds,
            job.Error == null ? null : JobLogText.UserMessage(job.Error, null), SystemJobs.ActionsFor(job.State));

    private static string ParseState(string? state)
    {
        if (string.IsNullOrEmpty(state)) return FailedState.StateName;

        return States.Contains(state, StringComparer.Ordinal)
            ? state
            : throw new InvalidFieldException("state",
                $"'{state}' is not a state of this list. Use one of: {string.Join(", ", States)}.");
    }

    private static SystemJobType? ParseType(string? type)
    {
        if (string.IsNullOrEmpty(type)) return null;

        var names = Enum.GetValues<SystemJobType>().ToDictionary(t => t.ToString().ToLowerInvariant(), StringComparer.Ordinal);
        return names.TryGetValue(type, out var parsed)
            ? parsed
            : throw new InvalidFieldException("type",
                $"'{type}' is not a type of system job. Use one of: {string.Join(", ", names.Keys)}.");
    }
}
